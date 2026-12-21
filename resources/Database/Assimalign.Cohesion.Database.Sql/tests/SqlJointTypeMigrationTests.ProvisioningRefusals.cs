using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlJointTypeMigrationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Joint TYPE preparation preserves the planner refusal and stored Boolean values")]
    public async Task ApplySchemaAsync_MissingAssignmentCast_ShouldRefuseDuringPreparation()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var source = AssignmentSchema<bool>();
        var target = AssignmentSchema<DateOnly>();
        await using var engine = await SqlDatabaseEngine.CreateBuilder("joint").BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("typed", timeout.Token);
        await database.ApplySchemaAsync(source, timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("INSERT INTO items VALUES (1, TRUE), (2, FALSE)", cancellationToken: timeout.Token);
        var table = Table(database);
        ulong generation = database.Catalog.DdlGeneration;

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await database.ApplySchemaAsync(target, timeout.Token));

        // Assert
        const string reason = "Column 'Value' cannot be cast automatically from BOOLEAN to DATE. " +
            "Supply an explicit CAST in USING, or drop an incompatible DEFAULT before changing the type.";
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03105");
        failure.Message.ShouldBe($"Schema migration planning refused: {reason} Nothing was changed.");
        var cause = failure.InnerException.ShouldBeOfType<DatabaseException>().InnerException.ShouldBeOfType<SqlPlanningException>();
        cause.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02064");
        cause.Message.ShouldBe(reason);
        database.Provisioning.ShouldNotBeNull().FailureCode.ShouldBe("CS03105");
        database.Catalog.PendingMigration.ShouldBeNull();
        database.Catalog.SchemaState!.ContentHash.ShouldBe(source.Hash);
        database.Catalog.DdlGeneration.ShouldBe(generation);
        Table(database).ShouldBeSameAs(table);
        (await RowsAsync(session, "SELECT Value FROM items ORDER BY Id", timeout.Token))
            .Select(row => row[0]).ShouldBe(new object?[] { true, false });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Joint TYPE uses an application assignment cast between built-in types")]
    public async Task ApplySchemaAsync_ApplicationAssignmentCast_ShouldPublishConvertedDates()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var source = AssignmentSchema<bool>();
        var target = AssignmentSchema<DateOnly>();
        var builder = SqlDatabaseEngine.CreateBuilder("joint");
        builder.Types.AddCast(SqlCast.Create<bool, DateOnly>(SqlType.Boolean, SqlType.Date,
            static value => new DateOnly(2024, 1, value ? 1 : 2), SqlCastContext.Assignment));
        await using var engine = await builder.BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("typed", timeout.Token);
        await database.ApplySchemaAsync(source, timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("INSERT INTO items VALUES (1, TRUE), (2, FALSE)", cancellationToken: timeout.Token);
        ulong generation = database.Catalog.DdlGeneration;

        // Act
        await database.ApplySchemaAsync(target, timeout.Token);

        // Assert
        database.Catalog.PendingMigration.ShouldBeNull();
        database.Catalog.SchemaState!.ContentHash.ShouldBe(target.Hash);
        database.Catalog.DdlGeneration.ShouldBe(generation + 1);
        Table(database).FindColumn("Value")!.Type.Type.ShouldBe(DatabaseType.Date);
        (await RowsAsync(session, "SELECT Value FROM items ORDER BY Id", timeout.Token))
            .Select(row => row[0]).ShouldBe(new object?[] { new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 2) });
    }

    private static SqlCompiledSchema AssignmentSchema<T>() => SqlSchema.Compile("typed", schema =>
    {
        schema.AllowDestructiveChanges();
        schema.Table<AssignmentRow<T>>("items", table =>
        {
            table.Key(row => row.Id);
            table.Column(row => row.Value);
        });
    });

    private sealed class AssignmentRow<T>
    {
        public int Id { get; init; }
        public T Value { get; init; } = default!;
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Portable planning: destructive policy refusal carries the provisioning identity")]
    public async Task ApplyAsync_PortablePolicyRefusal_ShouldReportCodedFailure()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = await Builder(await SeedAsync(guard.Token)).BuildAsync(guard.Token);
        var database = await engine.OpenDatabaseAsync("typed", guard.Token);
        var proposed = Source().Compile();
        var target = new SqlCompiledSchema(proposed.Format, proposed.Name, false, proposed.Types,
            proposed.Tables, proposed.Principals);
        // Changing the destructive opt-in alone is metadata-only; a dropped populated
        // table makes the planner exercise the permanent policy refusal instead.
        target = new SqlCompiledSchema(target.Format, target.Name, false, target.Types, [], target.Principals);

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await database.ApplySchemaAsync(target, guard.Token));

        // Assert
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03105");
        failure.Diagnostics.ShouldBe(failure.InnerException.ShouldBeOfType<SqlSchemaMigrationException>().Diagnostics);
        database.Provisioning.ShouldNotBeNull().FailureCode.ShouldBe("CS03105");
        database.Catalog.PendingMigration.ShouldBeNull();
        database.Catalog.SchemaState!.ContentHash.ShouldBe(proposed.Hash);
        database.OfflineError.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Joint reservation: imperative timeout returns its code and clears the report")]
    public async Task ApplyAsync_ReservationTimeout_ShouldClearImperativeReport()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var builder = Builder(await SeedAsync(guard.Token));
        builder.Options.LockTimeout = TimeSpan.FromMilliseconds(80);
        await using var engine = await builder.BuildAsync(guard.Token);
        var database = await engine.OpenDatabaseAsync("typed", guard.Token);
        await using var holder = await database.CreateSessionAsync(guard.Token);
        await using var transaction = await holder.BeginTransactionAsync(guard.Token);
        await holder.ExecuteAsync("UPDATE items SET Value=Value WHERE Id=1", cancellationToken: guard.Token);
        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await database.ApplySchemaAsync(Target().Compile(), guard.Token));
        // Assert
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03402");
        database.Provisioning.ShouldBeNull();
        database.Catalog.PendingMigration.ShouldBeNull();
        database.OfflineError.ShouldBeNull();
        await transaction.RollbackAsync(guard.Token);
        await database.ApplySchemaAsync(Target().Compile(), guard.Token);
    }
}
