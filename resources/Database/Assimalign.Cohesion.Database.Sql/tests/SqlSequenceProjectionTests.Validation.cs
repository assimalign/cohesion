using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSequenceProjectionTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Declared CHECK: refusal traversal enters subqueries once and stays linear")]
    [InlineData(64)][InlineData(256)]
    public void ValidateDeclaredCalls_SubqueryTree_ShouldVisitEachPersistedNodeOnce(int width)
    {
        // Arrange
        var statement = (SqlQueryStatement)new SqlQueryParser(new SqlQueryParserOptions { ExpressionNestingLimit = 1024 }).Parse(
            "SELECT (SELECT " + string.Join("+", Enumerable.Repeat("1", width)) + ") > 0");
        var predicate = ((SqlSelectExpression)statement.SqlExpression).Columns[0].Expression;
        int expected = SqlViewQuery.Nodes(predicate).Count();
        int visits = 0;
        SqlSequenceExecution.PersistedNodeVisited = () => visits++;
        try
        {
            // Act
            var failure = Should.Throw<DatabaseException>(() =>
                SqlPlanner.ValidateDeclaredCalls(predicate, SqlFunctionEnvironment.Standard.Catalog));

            // Assert
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS01075");
            visits.ShouldBe(expected);
            _output.WriteLine($"width={width}; persisted nodes={expected}; visits={visits}");
        }
        finally { SqlSequenceExecution.PersistedNodeVisited = null; }
    }
}
