using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlSystemViewPrimaryKeyTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - System views resolve the declared primary key through its enforcing index")]
    public async Task PrimaryKey_ShouldUseEnforcingIndexForReorderedReference()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("system-primary", new());
        var database = await engine.CreateDatabaseAsync("app", cancellationToken: CancellationToken.None);
        await using var session = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
        await session.ExecuteAsync(
            "CREATE TABLE items(tenant_id INT NOT NULL, id INT NOT NULL, parent_id INT, parent_tenant INT, CONSTRAINT pk_items PRIMARY KEY(tenant_id, id))",
            cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE UNIQUE INDEX other_key ON items(tenant_id, id)", cancellationToken: CancellationToken.None);

        // Act
        await session.ExecuteAsync(
            "ALTER TABLE items ADD CONSTRAINT fk_items FOREIGN KEY(parent_id, parent_tenant) REFERENCES items(id, tenant_id) ON DELETE CASCADE",
            cancellationToken: CancellationToken.None);

        // Assert
        var keys = await RowsAsync(session,
            "SELECT CONSTRAINT_NAME, CONSTRAINT_TYPE FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_NAME = 'items' AND CONSTRAINT_TYPE <> 'FOREIGN KEY' ORDER BY CONSTRAINT_NAME");
        keys.Count.ShouldBe(2);
        keys[0].ShouldBe(new object?[] { "other_key", "UNIQUE" });
        keys[1].ShouldBe(new object?[] { "pk_items", "PRIMARY KEY" });
        (await RowsAsync(session,
            "SELECT UNIQUE_CONSTRAINT_NAME, DELETE_RULE FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_NAME = 'fk_items'"))
            .Single().ShouldBe(new object?[] { "pk_items", "CASCADE" });
        var columns = await RowsAsync(session,
            "SELECT COLUMN_NAME, ORDINAL_POSITION FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE WHERE CONSTRAINT_NAME = 'pk_items' ORDER BY ORDINAL_POSITION");
        columns.Count.ShouldBe(2);
        columns[0].ShouldBe(new object?[] { "tenant_id", 1L });
        columns[1].ShouldBe(new object?[] { "id", 2L });
    }

    private static async Task<List<object?[]>> RowsAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None)).ShouldBeAssignableTo<DatabaseResultSet>();
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
        }
        return rows;
    }
}
