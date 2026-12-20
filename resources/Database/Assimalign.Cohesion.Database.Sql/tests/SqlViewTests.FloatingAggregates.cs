using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlViewTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Stored floating aggregate columns retain their values and types after reopen")]
    public async Task Open_FloatingAggregateView_ShouldRestoreTypesAndValues()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("view-floating", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await ExecuteAsync(session, "CREATE TABLE t (r REAL, d DOUBLE PRECISION)");
            await ExecuteAsync(session, "INSERT INTO t VALUES (16777216,CAST('1.0000000000000002' AS DOUBLE PRECISION)), (16777218,NULL)");
            await ExecuteAsync(session, "CREATE VIEW v AS SELECT SUM(r) AS sr, SUM(d) AS sd, AVG(r) AS ar, AVG(d) AS ad FROM t");
        }

        await using var reopened = SqlDatabaseEngine.Create("view-floating", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await restored.CreateSessionAsync(CancellationToken.None);
        await using var result = (DatabaseResultSet)await reader.ExecuteAsync("SELECT * FROM v", cancellationToken: CancellationToken.None);

        DatabaseType[] types = [DatabaseType.Float32, DatabaseType.Float64, DatabaseType.Float64, DatabaseType.Float64];
        restored.Catalog.Views.Single().Columns.Select(column => column.Type.Type).ShouldBe(types);
        result.Columns.Select(column => column.Type).ShouldBe(types);
        int count = 0;
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ShouldBe([33554432f, 1.0000000000000002d, 16777217d, 1.0000000000000002d]);
            count++;
        }
        count.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A stale NUMERIC column for SUM(REAL) fails only on read and allows compatible replacement or drop")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Open_StaleFloatingAggregateView_ShouldIsolateFailure(bool missingSignature, bool replace)
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("view-stale", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await ExecuteAsync(session, "CREATE TABLE t (r REAL)");
            await ExecuteAsync(session, "INSERT INTO t VALUES (16777216)");
            await ExecuteAsync(session, "CREATE VIEW source_v AS SELECT SUM(r) AS total FROM t");
            var source = database.Catalog.Views.Single();
            // Exercise both a missing pinned overload and a mismatched column with a valid pin.
            var signature = source.FunctionCalls.Single();
            string pin = missingSignature ? "F:" + SqlDefinitionBinder.Signature("SUM", [SqlType.AnyNumeric]) : signature;
            var dependencies = source.Dependencies.Select(key => key == signature ? pin : key).ToArray();
            var stale = new SqlCatalogView(source.Schema, "v", source.Definition,
                [new SqlCatalogColumn("total", SqlType.Numeric.Storage)], source.TableDependencies, dependencies, [pin]);
            await database.Catalog.CreateViewAsync(stale, cancellationToken: CancellationToken.None);
        }

        await using var reopened = SqlDatabaseEngine.Create("view-stale", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await restored.CreateSessionAsync(CancellationToken.None);
        var error = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(reader, "SELECT * FROM v"));

        error.Diagnostics[0].Code.ShouldBe("CS01009");
        (await RowsAsync(reader, "SELECT * FROM source_v")).ShouldHaveSingleItem().ShouldBe([16777216f]);
        if (replace)
        {
            await ExecuteAsync(reader, "CREATE OR REPLACE VIEW v AS SELECT CAST(SUM(r) AS NUMERIC) AS total FROM t");
            (await RowsAsync(reader, "SELECT * FROM v")).ShouldHaveSingleItem().ShouldBe([16777216m]);
        }
        await ExecuteAsync(reader, "DROP VIEW v");
        restored.Catalog.Views.ShouldHaveSingleItem().Name.ShouldBe("source_v");
    }
}
