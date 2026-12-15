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
    }
}
