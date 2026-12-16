using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Microsoft.VisualStudio.Shell;
using SqlPilot.Core.Database;
using SqlPilot.Package.Services;
using SqlPilot.Smo;
using SqlPilot.UI.Controls;
using SqlPilot.UI.ViewModels;
using Task = System.Threading.Tasks.Task;

namespace SqlPilot.Package
{
    public partial class SqlPilotToolWindowControl : UserControl
    {
        private readonly SqlPilotPackage _package;
        private UpdateInfo _pendingUpdate;
        private Task _indexWork = Task.CompletedTask;
        private int _indexWorkPending;
        private bool _refreshWaiting;

        public SearchViewModel ViewModel { get; }

        public ScopeViewModel ScopeViewModel { get; }

        public SqlPilotToolWindowControl(SqlPilotPackage package)
        {
            _package = package;

            InitializeComponent();

            ViewModel = new SearchViewModel(package.SearchEngine, package.FavoritesStore, package.RecentsStore);
            ViewModel.DebounceMs = package.SettingsProvider.GetSettings().SearchDebounceMs;
            SearchPanel.DataContext = ViewModel;

            ScopeViewModel = new ScopeViewModel(package.ScopeStore);
            ScopeViewModel.ScopeToggled += OnScopeToggled;
            ScopePanel.DataContext = ScopeViewModel;

            SearchPanel.ActionRequested += OnActionRequested;

            // Alt+S toggles the scope panel. Added in code rather than XAML because
            // InputBindings don't inherit DataContext, so a bound Command wouldn't resolve.
            InputBindings.Add(new KeyBinding(new RelayCommand(ToggleScopePanel), Key.S, ModifierKeys.Alt));
        }

        /// <summary>Alt+S — drives the toggle button so button, panel and state stay in sync.</summary>
        private void ToggleScopePanel()
        {
            ScopeButton.IsChecked = ScopeButton.IsChecked != true;

            if (ScopeButton.IsChecked == true)
                ScopePanelContent.FocusTree();
            else
                SearchPanel.FocusSearchBox();
        }

        /// <summary>
        /// Run one piece of index work -- a full refresh or a scope toggle -- after any
        /// that is already under way, never alongside it. A refresh clears the index and
        /// rebuilds it, so anything overlapping it is wiped or done twice, and the two
        /// would fight over the status line. The Refresh button and the scope tree stay
        /// disabled until the last queued piece has finished. UI thread only.
        /// </summary>
        private Task EnqueueIndexWork(Func<Task> work)
        {
            var previous = _indexWork;
            _indexWorkPending++;
            SetBusy(true);
            return _indexWork = RunAsync();

            async Task RunAsync()
            {
                try
                {
                    // Each piece reports its own errors, so a failure in the one before
                    // is not ours to rethrow. Letting it through would skip this piece
                    // and every one after it, and Refresh would do nothing from then on.
                    try { await previous; }
                    catch (Exception ex) { Debug.WriteLine($"SqlPilot: earlier index work failed: {ex.Message}"); }

                    await work();
                }
                finally
                {
                    if (--_indexWorkPending == 0)
                        SetBusy(false);
                }
            }
        }

        /// <summary>
        /// Rebuild the whole index. Requests made while a refresh is still waiting its
        /// turn collapse into that one; a request made once it has started (the watcher
        /// spotting another server mid-run) gets one more run afterwards.
        /// </summary>
        public Task RefreshIndexAsync()
        {
            if (_refreshWaiting)
                return _indexWork;

            _refreshWaiting = true;
            return EnqueueIndexWork(() =>
            {
                _refreshWaiting = false;
                return RefreshIndexCoreAsync();
            });
        }

        private async Task RefreshIndexCoreAsync()
        {
            try
            {
                IndexStatus.Text = "Indexing...";

                var servers = _package.ObjectExplorerBridge.GetConnectedServerNames();

                if (servers.Count == 0)
                {
                    IndexStatus.Text = "No servers connected. Connect to a server in Object Explorer.";
                    return;
                }

                _package.SearchEngine.ClearAll();
                ScopeViewModel.PruneServers(servers);

                // One server at a time, each on its own: the index was just cleared, so a
                // server that can't be reached (login disabled, instance stopped) must not
                // take the servers after it down with it.
                var failures = new List<string>();
                foreach (var serverName in servers)
                {
                    try
                    {
                        await IndexServerAsync(serverName);
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{serverName} ({ex.GetBaseException().Message})");
                        Debug.WriteLine($"SqlPilot index error for {serverName}: {ex}");
                    }
                }

                ScopeViewModel.UpdateSummary();
                string status = ScopeViewModel.DescribeIndexStatus(_package.SearchEngine.GetIndexedObjectCount());
                if (failures.Count > 0)
                    status += $" Could not index {string.Join("; ", failures)}";
                IndexStatus.Text = status;

                // Re-run any pending search now that the index is populated
                ViewModel.Rerun();
            }
            catch (Exception ex)
            {
                IndexStatus.Text = $"Indexing error: {ex.Message}";
                Debug.WriteLine($"SqlPilot index error: {ex}");
            }
        }

        /// <summary>
        /// Index a set of databases on one server. Parallelized — each SMO call creates
        /// its own connection — with concurrency capped so we don't exhaust the
        /// connection pool on servers with hundreds of databases.
        /// </summary>
        private async Task IndexDatabasesAsync(
            string serverName, IDatabaseObjectProvider provider, IReadOnlyList<string> databases)
        {
            int completedDbs = 0;
            IndexStatus.Text = $"Indexing {serverName} (0/{databases.Count})...";

            using (var throttle = new System.Threading.SemaphoreSlim(20))
            {
                var dbTasks = databases.Select(async dbName =>
                {
                    await throttle.WaitAsync();
                    try
                    {
                        await Task.Run(() => _package.SearchEngine.RefreshIndexAsync(serverName, dbName, provider));
                        int done = System.Threading.Interlocked.Increment(ref completedDbs);
                        // Assigned, not posted to the dispatcher: this method is entered
                        // from the UI thread and nothing here configures the awaits away
                        // from it, so we are already on it. Posting instead would queue an
                        // update that could run after the caller writes the final status
                        // and leave "Indexing ..." on screen for good.
                        IndexStatus.Text = $"Indexing {serverName} ({done}/{databases.Count}) — {dbName}";
                    }
                    finally
                    {
                        throttle.Release();
                    }
                }).ToList();

                await Task.WhenAll(dbTasks);
            }
        }

        private void OnScopeToggled(object sender, ScopeToggleEventArgs e)
        {
            _ = EnqueueIndexWork(() => ApplyScopeToggleAsync(e));
        }

        /// <summary>
        /// Bring the index in line with a scope toggle. Excluding drops the affected
        /// buckets; including spot-indexes just what came back into scope, so no full
        /// re-index is needed either way.
        /// </summary>
        private async Task ApplyScopeToggleAsync(ScopeToggleEventArgs e)
        {
            try
            {
                if (e.DatabaseName == null)
                {
                    if (e.Included)
                        await IndexServerAsync(e.ServerName, ScopeViewModel.GetDatabaseNames(e.ServerName));
                    else
                        _package.SearchEngine.ClearServer(e.ServerName);
                }
                else
                {
                    if (e.Included)
                        await IndexDatabasesAsync(e.ServerName, CreateProvider(e.ServerName), new[] { e.DatabaseName });
                    else
                        _package.SearchEngine.ClearDatabase(e.ServerName, e.DatabaseName);
                }

                IndexStatus.Text = ScopeViewModel.DescribeIndexStatus(_package.SearchEngine.GetIndexedObjectCount());
                ViewModel.Rerun();
            }
            catch (Exception ex)
            {
                IndexStatus.Text = $"Scope update error: {ex.Message}";
                Debug.WriteLine($"SqlPilot scope error: {ex}");
            }
        }

        /// <summary>
        /// Index every in-scope database on one server. <paramref name="databases"/> lets a
        /// caller that already knows the list (a scope toggle re-reads it off the tree) skip
        /// the connect + metadata round trip.
        /// </summary>
        private async Task IndexServerAsync(string serverName, IReadOnlyList<string> databases = null)
        {
            IndexStatus.Text = $"Connecting to {serverName}...";
            var provider = CreateProvider(serverName);

            if (databases == null)
            {
                // A server that's out of scope and already in the tree doesn't need
                // re-enumerating — that's the connect the user excluded it to avoid.
                var known = ScopeViewModel.GetDatabaseNames(serverName);
                if (known.Count > 0 && !_package.ScopeStore.IsServerIncluded(serverName))
                {
                    databases = known;
                }
                else
                {
                    IndexStatus.Text = $"Loading databases from {serverName}...";
                    databases = await provider.GetDatabaseNamesAsync(serverName);

                    // Enumerated even for out-of-scope servers we haven't seen yet: one
                    // cheap metadata query is what keeps the scope tree and the
                    // "x of y database(s)" status honest. The expensive part — crawling
                    // each database's objects — is what scope skips.
                    ScopeViewModel.MergeServer(serverName, databases);
                }
            }

            var inScope = databases
                .Where(db => _package.ScopeStore.IsDatabaseIncluded(serverName, db))
                .ToList();

            if (inScope.Count > 0)
                await IndexDatabasesAsync(serverName, provider, inScope);
        }

        private SmoDatabaseObjectProvider CreateProvider(string serverName)
            => new SmoDatabaseObjectProvider(_package.ObjectExplorerBridge.GetConnectionInfo(serverName));

        private void SetBusy(bool busy)
        {
            RefreshButton.IsEnabled = !busy;
            ScopePanelContent.SetTreeEnabled(!busy);
        }

        private void OnActionRequested(DatabaseObject obj, string action)
        {
            if (obj == null) return;

            _package.RecentsStore.RecordAccess(obj);
            _package.RecentsStore.Save();

            ThreadHelper.ThrowIfNotOnUIThread();
            var settings = _package.SettingsProvider.GetSettings();

            switch (action)
            {
                case SearchActions.SelectTop:
                    _package.ScriptingBridge.ScriptSelectTopN(obj, settings.SelectTopNCount);
                    break;
                case SearchActions.ScriptCreate:
                    _package.ScriptingBridge.ScriptCreate(obj);
                    break;
                case SearchActions.ScriptAlter:
                    _package.ScriptingBridge.ScriptAlter(obj);
                    break;
                case SearchActions.Execute:
                    _package.ScriptingBridge.ScriptExecute(obj);
                    break;
                case SearchActions.EditData:
                    _package.ScriptingBridge.EditTableData(obj, settings.SelectTopNCount);
                    break;
                case SearchActions.DesignTable:
                    _package.ScriptingBridge.DesignTable(obj);
                    break;
                case SearchActions.Locate:
                    _ = LocateAsync(obj);
                    break;
                case SearchActions.Secondary: // hunting-dog parity for Right-arrow
                    switch (obj.ObjectType)
                    {
                        case DatabaseObjectType.Table:
                            _package.ScriptingBridge.EditTableData(obj, settings.SelectTopNCount);
                            break;
                        case DatabaseObjectType.StoredProcedure:
                        case DatabaseObjectType.ScalarFunction:
                        case DatabaseObjectType.TableValuedFunction:
                            _package.ScriptingBridge.ScriptExecute(obj);
                            break;
                        // View / Synonym: no secondary action (matches hunting-dog)
                    }
                    break;
                default: // SearchActions.Default — matches the bold/Enter item in each context menu
                    switch (obj.ObjectType)
                    {
                        case DatabaseObjectType.Table:
                        case DatabaseObjectType.View:
                            _package.ScriptingBridge.ScriptSelectTopN(obj, settings.SelectTopNCount);
                            break;
                        case DatabaseObjectType.StoredProcedure:
                        case DatabaseObjectType.ScalarFunction:
                        case DatabaseObjectType.TableValuedFunction:
                            _package.ScriptingBridge.ScriptAlter(obj);
                            break;
                        default: // Synonym, etc. — no ALTER form, show CREATE
                            _package.ScriptingBridge.ScriptCreate(obj);
                            break;
                    }
                    break;
            }
        }

        private async Task LocateAsync(DatabaseObject obj)
        {
            bool found = await _package.ObjectExplorerBridge.NavigateToObjectAsync(obj);

            // The line under the results, which the next search replaces.
            ViewModel.StatusText = found
                ? $"Located {obj.QualifiedName}"
                : $"Could not find {obj.QualifiedName} in Object Explorer (a filter may be hiding it)";
        }

        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            await RefreshIndexAsync();
        }

        public void FocusSearch()
        {
            SearchPanel.FocusSearchBox();
        }

        public void ShowUpdateNotification(string version, string releaseUrl)
        {
            _pendingUpdate = new UpdateInfo
            {
                IsUpdateAvailable = true,
                LatestVersion = version,
                ReleaseUrl = releaseUrl
            };
            UpdateText.Text = $"SQL Pilot {version} is available.";
            UpdateBar.ToolTip = "Click X to skip this version.";
            UpdateBar.Visibility = Visibility.Visible;
        }

        private void DownloadButton_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(_pendingUpdate?.ReleaseUrl))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = _pendingUpdate.ReleaseUrl,
                    UseShellExecute = true
                });
            }
            UpdateBar.Visibility = Visibility.Collapsed;
        }

        private void DismissButton_Click(object sender, RoutedEventArgs e)
        {
            // Dismiss = "skip this version" — don't nag the user again for the same release
            if (_pendingUpdate != null)
            {
                var settings = _package.SettingsProvider.GetSettings();
                settings.SkippedVersion = _pendingUpdate.LatestVersion;
                _package.SettingsProvider.SaveSettings(settings);
            }
            UpdateBar.Visibility = Visibility.Collapsed;
        }
    }
}
