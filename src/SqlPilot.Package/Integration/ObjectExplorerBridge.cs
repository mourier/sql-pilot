using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.Shell;
using SqlPilot.Core.Database;
using Task = System.Threading.Tasks.Task;

namespace SqlPilot.Package.Integration
{
    public sealed class ObjectExplorerBridge
    {
        private readonly IServiceProvider _serviceProvider;
        private object _objectExplorerService;
        private Type _oeServiceType;
        private readonly Dictionary<string, ConnectionDescriptor> _connectionCache =
            new Dictionary<string, ConnectionDescriptor>(StringComparer.OrdinalIgnoreCase);

        public ObjectExplorerBridge(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        }

        private object GetObjectExplorerService()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (_objectExplorerService != null)
                return _objectExplorerService;

            if (_oeServiceType == null)
            {
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    _oeServiceType = assembly.GetType(
                        "Microsoft.SqlServer.Management.UI.VSIntegration.ObjectExplorer.IObjectExplorerService");
                    if (_oeServiceType != null) break;
                }
            }

            if (_oeServiceType != null)
                _objectExplorerService = _serviceProvider.GetService(_oeServiceType);

            return _objectExplorerService;
        }

        private object GetObjectExplorerControl()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var oes = GetObjectExplorerService();
            if (oes == null) return null;

            var treeProp = oes.GetType().GetProperty("Tree",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);

            return treeProp?.GetValue(oes);
        }

        private const string NodeInformationTypeName =
            "Microsoft.SqlServer.Management.UI.VSIntegration.ObjectExplorer.INodeInformation";

        /// <summary>
        /// Every server connected in Object Explorer, whichever node is selected.
        /// Also refreshes the cached connection for each one.
        /// </summary>
        public IReadOnlyList<string> GetConnectedServerNames()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // A root we can't read a connection from is skipped rather than listed by
            // its node text: with no connection it could only be indexed as an empty server.
            foreach (var nodeInfo in GetRootNodeInfos())
                AddServer(nodeInfo, results, seen);

            // Last resort: only sees the nodes the user has selected.
            if (results.Count == 0)
                TryGetFromSelectedNodes(results, seen);

            return results;
        }

        private void AddServer(object nodeInfo, List<string> results, HashSet<string> seen)
        {
            try
            {
                string serverName = ExtractConnectionFromNodeInfo(nodeInfo);
                if (!string.IsNullOrEmpty(serverName) && seen.Add(serverName))
                    results.Add(serverName);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SqlPilot: node connection error: {ex.Message}");
            }
        }

        /// <summary>
        /// The INodeInformation of every Object Explorer root node that hands one out. Not
        /// filtered by server type, and a server connected twice has two roots. Empty when
        /// the tree or the type can't be reached.
        /// </summary>
        private List<object> GetRootNodeInfos()
        {
            var infos = new List<object>();

            // Tree IS the TreeView (ObjectExplorerControl derives from it) -- it has no
            // child controls, so searching its Controls for one finds nothing.
            if (!(GetObjectExplorerControl() is TreeView treeView)) return infos;

            foreach (TreeNode root in treeView.Nodes)
            {
                try
                {
                    var nodeInfo = GetNodeInfo(root);
                    if (nodeInfo != null) infos.Add(nodeInfo);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"SqlPilot: root node error: {ex.Message}");
                }
            }

            return infos;
        }

        /// <summary>
        /// The INodeInformation of an object's node, or null when Object Explorer has none
        /// for it. Loads whatever levels of the tree are not loaded yet, on this thread.
        /// </summary>
        /// <remarks>
        /// Looks only under the server the object was indexed from, recognised by the
        /// connection name both sides read off the same root. The same database and object
        /// on another connected server is a different object, so there is no falling back
        /// to the other roots, and no guessing from names that look alike.
        /// </remarks>
        public object FindNode(DatabaseObject obj)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var oeService = GetObjectExplorerService();
            var findNode = oeService?.GetType().GetMethod("FindNode", BindingFlags.Public | BindingFlags.Instance);
            if (findNode == null) return null;

            foreach (var root in GetRootNodeInfos())
            {
                if (!IsOnServer(root, obj.ServerName)) continue;

                // Analysis Services and the like can be connected under the same name.
                var rootUrn = GetContext(root);
                if (rootUrn == null || !rootUrn.StartsWith("Server[", StringComparison.Ordinal)) continue;

                var urn = ObjectUrn.Build(rootUrn, obj);
                if (urn == null) return null;

                // SSMS searches every connected server for the URN, and two servers can
                // carry the same name in theirs.
                var node = findNode.Invoke(oeService, new object[] { urn });
                if (node != null && IsOnServer(node, obj.ServerName)) return node;
            }

            return null;
        }

        // OE tree nodes hand out their INodeInformation as a service.
        private static object GetNodeInfo(TreeNode node)
        {
            var nodeInfoType = ReflectionTypeCache.FindType(NodeInformationTypeName);
            return nodeInfoType == null ? null : (node as IServiceProvider)?.GetService(nodeInfoType);
        }

        private static string GetContext(object nodeInfo) => GetProperty(nodeInfo, "Context");

        private static bool IsOnServer(object nodeInfo, string serverName)
        {
            var conn = nodeInfo.GetType().GetProperty("Connection")?.GetValue(nodeInfo);
            var name = conn?.GetType().GetProperty("ServerName")?.GetValue(conn)?.ToString();
            return string.Equals(name, serverName, StringComparison.OrdinalIgnoreCase);
        }

        public ConnectionDescriptor GetConnectionInfo(string serverName)
        {
            _connectionCache.TryGetValue(serverName, out var conn);
            return conn;
        }

        private void TryGetFromSelectedNodes(List<string> results, HashSet<string> seen)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            try
            {
                var oes = GetObjectExplorerService();
                if (oes == null) return;

                var method = oes.GetType().GetMethod("GetSelectedNodes",
                    BindingFlags.Public | BindingFlags.Instance);
                if (method == null) return;

                var args = new object[] { 0, null };
                method.Invoke(oes, args);
                var nodes = args[1] as Array;
                if (nodes == null) return;

                foreach (var node in nodes)
                    if (node != null) AddServer(node, results, seen);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SqlPilot: GetSelectedNodes error: {ex.Message}");
            }
        }

        private string ExtractConnectionFromNodeInfo(object nodeInfo)
        {
            var connProp = nodeInfo.GetType().GetProperty("Connection");
            if (connProp == null) return null;

            var conn = connProp.GetValue(nodeInfo);
            if (conn == null) return null;

            var serverName = conn.GetType().GetProperty("ServerName")?.GetValue(conn)?.ToString();
            if (string.IsNullOrEmpty(serverName)) return null;

            // Build a structured ConnectionDescriptor instead of passing raw object
            var descriptor = new ConnectionDescriptor
            {
                ServerName = serverName,
                ConnectionString = conn.GetType().GetProperty("ConnectionString")?.GetValue(conn)?.ToString(),
                UserName = conn.GetType().GetProperty("UserName")?.GetValue(conn)?.ToString(),
                Password = conn.GetType().GetProperty("Password")?.GetValue(conn)?.ToString(),
            };

            var useIntegrated = conn.GetType().GetProperty("UseIntegratedSecurity")?.GetValue(conn);
            descriptor.UseIntegratedSecurity = useIntegrated is bool b && b;
            descriptor.RawConnectionInfo = conn;

            _connectionCache[serverName] = descriptor;
            return serverName;
        }

        /// <summary>
        /// Select an object's node in Object Explorer, expanded, opening the tree down to
        /// it. False when the tree has no node for it: a filter on the folder hides it, it
        /// was dropped since it was indexed, or it is a temporal history table, which sits
        /// under its own table rather than in the folder. UI thread only.
        /// </summary>
        public async Task<bool> NavigateToObjectAsync(DatabaseObject obj)
        {
            // A folder that is already loading fills in on another thread, so it cannot be
            // read yet. Give it as long as a slow server may reasonably need.
            for (int attempt = 0; attempt < 100; attempt++)
            {
                if (TryNavigateToObject(obj, out bool stillLoading)) return true;
                if (!stillLoading) return false;
                await Task.Delay(200);
            }

            return false;
        }

        private bool TryNavigateToObject(DatabaseObject obj, out bool stillLoading)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            stillLoading = false;

            // Loading the folders on the way blocks this thread while the server answers.
            var cursor = Cursor.Current;
            Cursor.Current = Cursors.WaitCursor;
            try
            {
                var node = FindTreeNode(obj, ref stillLoading);
                if (node == null) return false;

                var oeService = GetObjectExplorerService();
                var synchronize = oeService?.GetType().GetMethod("SynchronizeTree", BindingFlags.Public | BindingFlags.Instance);
                if (synchronize == null) return false;

                // Brings Object Explorer to the front, selects the node and expands it.
                synchronize.Invoke(oeService, new[] { GetNodeInfo(node) });
                return node.IsSelected;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SqlPilot NavigateToObject: {ex.InnerException?.Message ?? ex.Message}");
                return false;
            }
            finally
            {
                Cursor.Current = cursor;
            }
        }

        /// <summary>
        /// The object's node in the tree itself, loading the folders above it.
        /// </summary>
        /// <remarks>
        /// Not <see cref="FindNode"/>: that also looks in folders Object Explorer has but
        /// does not show (there is one Scalar-valued Functions folder per range of server
        /// versions), and what it finds there has no tree node to select.
        /// </remarks>
        private TreeNode FindTreeNode(DatabaseObject obj, ref bool stillLoading)
        {
            var typeName = ObjectUrn.TypeName(obj.ObjectType);
            if (typeName == null || !(GetObjectExplorerControl() is TreeView treeView)) return null;

            foreach (TreeNode root in treeView.Nodes)
            {
                var rootInfo = GetNodeInfo(root);
                if (rootInfo == null || !IsOnServer(rootInfo, obj.ServerName)) continue;

                var rootUrn = GetContext(rootInfo);
                if (rootUrn == null || !rootUrn.StartsWith("Server[", StringComparison.Ordinal)) continue;

                var database = FindBelow(root, ObjectUrn.ForDatabase(rootUrn, obj), "Database", null, ref stillLoading);
                if (database == null) continue;

                var node = FindBelow(database, ObjectUrn.Build(rootUrn, obj), typeName, obj.SchemaName, ref stillLoading);
                if (node != null) return node;
            }

            return null;
        }

        /// <summary>
        /// Looks for a URN among a node's children and in the folders between. A folder is
        /// recognised by having the same URN as the node it is in.
        /// </summary>
        private static TreeNode FindBelow(
            TreeNode parent, string urn, string typeName, string schemaName, ref bool stillLoading)
        {
            if (!LoadChildren(parent))
            {
                stillLoading = true;
                return null;
            }

            var parentUrn = GetContext(GetNodeInfo(parent));
            var folders = new List<KeyValuePair<int, TreeNode>>();

            foreach (TreeNode child in parent.Nodes)
            {
                var info = GetNodeInfo(child);
                if (info == null) continue;

                var childUrn = GetContext(info);
                if (childUrn == urn) return child;
                if (childUrn != parentUrn) continue;

                // Opening this one can ask to install the diagram support objects.
                if (GetProperty(info, "UrnPath") == "Server/Database/DatabaseDiagramsFolder") continue;

                var hint = GetQueryHint(info);
                if (!ObjectUrn.FolderMayHold(hint, typeName)) continue;

                // Grouped by schema, there is a folder per schema, and opening the object's
                // own first saves loading the others. Folders that do not say what they
                // hold (Storage, Query Store) come last.
                int rank = schemaName != null && GetProperty(info, "Name") == schemaName ? 0
                    : string.IsNullOrEmpty(hint) ? 2 : 1;
                folders.Add(new KeyValuePair<int, TreeNode>(rank, child));
            }

            foreach (var folder in folders.OrderBy(f => f.Key))
            {
                var found = FindBelow(folder.Value, urn, typeName, schemaName, ref stillLoading);
                if (found != null) return found;
            }

            return null;
        }

        /// <summary>
        /// Loads a node's children on this thread, unless they are there already. False
        /// when another thread is still at it.
        /// </summary>
        private static bool LoadChildren(TreeNode node)
        {
            var type = node.GetType();
            type.GetMethod("EnumerateChildren", new[] { typeof(bool) })?.Invoke(node, new object[] { false });
            return !(type.GetProperty("Expanding")?.GetValue(node) is bool expanding && expanding);
        }

        private static string GetQueryHint(object nodeInfo)
            => nodeInfo.GetType().GetProperty("Item", new[] { typeof(string) })
                ?.GetValue(nodeInfo, new object[] { "QueryHint" })?.ToString();

        private static string GetProperty(object nodeInfo, string name)
            => nodeInfo.GetType().GetProperty(name)?.GetValue(nodeInfo)?.ToString();
    }
}
