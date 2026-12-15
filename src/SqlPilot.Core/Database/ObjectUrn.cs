namespace SqlPilot.Core.Database
{
    /// <summary>
    /// Builds the URN that identifies an object's node in Object Explorer.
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
            string type = SmoTypeName(obj.ObjectType);
            if (type == null) return null;

            return $"{rootUrn}/Database[@Name='{Escape(obj.DatabaseName)}']"
                + $"/{type}[@Name='{Escape(obj.ObjectName)}' and @Schema='{Escape(obj.SchemaName)}']";
        }

        private static string SmoTypeName(DatabaseObjectType type)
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

        private static string Escape(string name) => name?.Replace("'", "''");
    }
}
