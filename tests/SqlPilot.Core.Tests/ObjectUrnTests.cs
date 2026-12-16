using FluentAssertions;
using SqlPilot.Core.Database;
using Xunit;

namespace SqlPilot.Core.Tests
{
    public class ObjectUrnTests
    {
        private const string Root = "Server[@Name='HOST']";

        private static DatabaseObject Obj(
            DatabaseObjectType type, string database = "Sales", string schema = "dbo", string name = "Thing")
            => new DatabaseObject
            {
                ServerName = "host",
                DatabaseName = database,
                SchemaName = schema,
                ObjectName = name,
                ObjectType = type
            };

        [Theory]
        [InlineData(DatabaseObjectType.Table, "Table")]
        [InlineData(DatabaseObjectType.View, "View")]
        [InlineData(DatabaseObjectType.StoredProcedure, "StoredProcedure")]
        [InlineData(DatabaseObjectType.ScalarFunction, "UserDefinedFunction")]
        [InlineData(DatabaseObjectType.TableValuedFunction, "UserDefinedFunction")]
        [InlineData(DatabaseObjectType.Synonym, "Synonym")]
        public void Build_UsesTheSmoTypeName(DatabaseObjectType type, string smoName)
        {
            ObjectUrn.Build(Root, Obj(type)).Should().Be(
                $"Server[@Name='HOST']/Database[@Name='Sales']/{smoName}[@Name='Thing' and @Schema='dbo']");
        }

        [Fact]
        public void Build_DoublesQuotesInNames()
        {
            ObjectUrn.Build(Root, Obj(DatabaseObjectType.Table, "Bob's", "o'neil", "it's")).Should().Be(
                "Server[@Name='HOST']/Database[@Name='Bob''s']/Table[@Name='it''s' and @Schema='o''neil']");
        }

        [Fact]
        public void Build_KeepsTheRootAsObjectExplorerWroteIt()
        {
            ObjectUrn.Build("Server[@Name='O''HOST\\SQL']", Obj(DatabaseObjectType.View))
                .Should().StartWith("Server[@Name='O''HOST\\SQL']/Database[");
        }

        [Fact]
        public void Build_ReturnsNullForATypeWithoutItsOwnNode()
        {
            ObjectUrn.Build(Root, Obj(DatabaseObjectType.Schema)).Should().BeNull();
        }

        [Fact]
        public void ForDatabase_IsTheStartOfTheObjectUrn()
        {
            var obj = Obj(DatabaseObjectType.Table, "Bob's");

            ObjectUrn.ForDatabase(Root, obj).Should().Be("Server[@Name='HOST']/Database[@Name='Bob''s']");
            ObjectUrn.Build(Root, obj).Should().StartWith(ObjectUrn.ForDatabase(Root, obj) + "/");
        }

        // Hints as the hierarchy definitions of SSMS 18, 20 and 22 carry them.
        [Theory]
        [InlineData("Table", "Table")]
        [InlineData("ExternalTable", "Table")]
        [InlineData("FileTable", "Table")]
        [InlineData("DroppedLedgerView", "View")]
        [InlineData("UserDefinedFunction[(@FunctionType=3 or @FunctionType=2)]", "UserDefinedFunction")]
        [InlineData("StoredProcedure;UserDefinedFunction;UserDefinedAggregate", "UserDefinedFunction")]
        [InlineData("Database[@IsDatabaseSnapshot = 1]/Option", "Database")]
        [InlineData("StoredProcedure[@IsSystemObject = false()]", "StoredProcedure")]
        [InlineData(null, "Table")]
        [InlineData("", "Table")]
        public void FolderMayHold_AcceptsAFolderThatCouldContainTheType(string hint, string type)
        {
            ObjectUrn.FolderMayHold(hint, type).Should().BeTrue();
        }

        [Theory]
        [InlineData("View", "Table")]
        [InlineData("StoredProcedure;UserDefinedFunction;UserDefinedTableType", "Table")]
        [InlineData("UserDefinedFunction[@FunctionType=1]", "StoredProcedure")]
        [InlineData("ServiceBroker/BrokerPriority;ServiceBroker/ServiceQueue", "Synonym")]
        [InlineData("DatabaseDiagram", "Table")]
        [InlineData("Table[@IsSystemObject = true()]", "Table")]
        [InlineData("View[@IsSystemObject=1]", "View")]
        public void FolderMayHold_RejectsAFolderOfOtherTypesOrSystemObjects(string hint, string type)
        {
            ObjectUrn.FolderMayHold(hint, type).Should().BeFalse();
        }
    }
}
