using System;
using System.Text.RegularExpressions;

namespace SqlPilot.Core.Database
{
    /// <summary>
    /// What it takes to find an object's node in Object Explorer: the URN that identifies
    /// it, and which folders can lead to it.
    /// </summary>
    public static class ObjectUrn
    {
        /// <param name="rootUrn">
        /// The server node's own URN, as Object Explorer wrote it. The server name in it is
        /// not always the one connected to (an IP address, an alias, Azure's short name),
        /// so it cannot be built from <see cref="DatabaseObject.ServerName"/>.
        /// </param>
        /// <param name="obj">The object to identify.</param>
        /// <returns>The URN, or null for a type that has no node of its own.</returns>
        public static string Build(string rootUrn, DatabaseObject obj)
        {
            string type = TypeName(obj.ObjectType);
            if (type == null) return null;

            return ForDatabase(rootUrn, obj)
                + $"/{type}[@Name='{Escape(obj.ObjectName)}' and @Schema='{Escape(obj.SchemaName)}']";
        }

        /// <summary>The URN of the database the object is in.</summary>
        public static string ForDatabase(string rootUrn, DatabaseObject obj)
            => $"{rootUrn}/Database[@Name='{Escape(obj.DatabaseName)}']";

        /// <summary>
        /// Whether an Object Explorer folder can have nodes of a type somewhere below it,
        /// going by the folder's <c>QueryHint</c>: a list of types separated by semicolons,
        /// each with an optional filter or path after it. Special kinds have names of their
        /// own there that end in the type (<c>ExternalTable</c>, <c>DroppedLedgerView</c>).
        /// A folder without a hint can hold anything. One for system objects is no use,
        /// since those are not indexed.
        /// </summary>
        public static bool FolderMayHold(string queryHint, string typeName)
        {
            if (string.IsNullOrEmpty(queryHint)) return true;

            foreach (var entry in queryHint.Split(';'))
            {
                int end = entry.IndexOfAny(new[] { '[', '/' });
                var name = (end < 0 ? entry : entry.Substring(0, end)).Trim();
                if (name.EndsWith(typeName, StringComparison.Ordinal) && !SystemObjectsOnly.IsMatch(entry))
                    return true;
            }

            return false;
        }

        /// <summary>The type's name in a URN, or null when it has no node of its own.</summary>
        public static string TypeName(DatabaseObjectType type)
        {
            switch (type)
            {
                case DatabaseObjectType.Table: return "Table";
                case DatabaseObjectType.View: return "View";
                case DatabaseObjectType.StoredProcedure: return "StoredProcedure";
                case DatabaseObjectType.ScalarFunction:
                case DatabaseObjectType.TableValuedFunction: return "UserDefinedFunction";
                case DatabaseObjectType.Synonym: return "Synonym";
                default: return null;
            }
        }

        // Written as "= true()" or "=1", depending on the folder.
        private static readonly Regex SystemObjectsOnly = new Regex(@"@IsSystemObject\s*=\s*(1|true)");

        private static string Escape(string name) => name?.Replace("'", "''");
    }
}
