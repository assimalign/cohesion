using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>Verifies persisted SQL text and the constraints and index rebuilt from it.</summary>
public sealed class SqlRegexPersistenceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Regex: reopened defaults, checks, views and partial indexes execute their canonical text")]
    public async Task OpenDatabaseAsync_StoredOperators_ShouldPreserveDefinitionsAndEnforcePredicates()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        string[] stored;
        await using (var engine = SqlDatabaseEngine.Create("regex-storage", new() { StorageStrategy = storage }))
        {
            var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await db.CreateSessionAsync(CancellationToken.None);
            await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t(k INT, s TEXT, accepted BOOLEAN DEFAULT ('X' ~* 'x'), CONSTRAINT letters CHECK (s SIMILAR TO '[a-z]+'))");
            await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE UNIQUE INDEX only_a ON t(k) WHERE s ~ '^a'");
            await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE VIEW matches AS SELECT k ^ 2 AS squared, s !~* 'z' AS matched, accepted FROM t");
            await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE VIEW power_call AS SELECT POWER(k, 2) AS similar FROM t");
            await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t(k,s) VALUES (3,'apple')");
            stored = Definitions(db);
            stored[0].ShouldBe("'X' ~* 'x'");
            stored[1].ShouldBe("s SIMILAR TO '[a-z]+'");
            stored[2].ShouldBe("s ~ '^a'");
            stored[3].ShouldBe("SELECT POWER(t.k, 2) AS squared, t.s !~* 'z' AS matched, t.accepted FROM t");
            stored[4].ShouldBe("SELECT POWER(t.k, 2) AS similar FROM t");
        }

        // Act
        await using var reopened = SqlDatabaseEngine.Create("regex-storage", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await restored.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(reader, "INSERT INTO t(k,s) VALUES (3,'zebra')");
        var invalid = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.ExecuteAsync(reader, "INSERT INTO t(k,s) VALUES (4,'!')"));
        var duplicate = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.ExecuteAsync(reader, "INSERT INTO t(k,s) VALUES (3,'apricot')"));

        // Assert
        Definitions(restored).ShouldBe(stored);
        invalid.Diagnostics.ShouldContain(d => d.Code != null && d.Code.StartsWith("CS03", StringComparison.Ordinal));
        duplicate.Diagnostics.ShouldContain(d => d.Code != null && d.Code.StartsWith("CS03", StringComparison.Ordinal));
        (await SqlPredicateExecutionTests.RowsAsync(reader, "SELECT squared,matched,accepted FROM matches ORDER BY matched"))
            .ShouldBe(new object?[][] { [9m, false, true], [9m, true, true] });
    }

    private static string[] Definitions(SqlDatabase db)
    {
        db.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        return [table.Columns.Single(c => c.Name == "accepted").DefaultLiteral!,
            table.Constraints.Single(c => c.Name == "letters").CheckExpression!,
            db.Catalog.GetIndexes(table.ObjectId).Single(i => i.Name == "only_a").Predicate!,
            db.Catalog.Views.Single(v => v.Name == "matches").Definition,
            db.Catalog.Views.Single(v => v.Name == "power_call").Definition];
    }
}
