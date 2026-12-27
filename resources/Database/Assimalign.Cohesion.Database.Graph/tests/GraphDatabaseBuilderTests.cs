using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphDatabaseEventSourceCollection))]
public sealed class GraphDatabaseBuilderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "graph-declaration-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); }
    }

    private GraphDatabaseEngineBuilder Builder()
    {
        var builder = GraphDatabaseEngine.CreateBuilder("inventory");
        builder.Options.RootPath = _root;
        return builder;
    }

    private static ValueTask<IReadOnlyList<string>> Statements(params string[] statements)
        => ValueTask.FromResult<IReadOnlyList<string>>(statements);

    [Fact(DisplayName = "Cohesion Test [Graph] - A declaration reserves its name during configuration and releases it on failure")]
    public async Task AddDatabase_Configure_ShouldReserveNameAndFreezeAllChanges()
    {
        // Arrange
        var builder = Builder();
        var sentinel = new InvalidOperationException("configuration");
        GraphDatabaseBuilder? retained = null;

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => builder.AddDatabase("Shop", database =>
        {
            Should.Throw<InvalidOperationException>(() => builder.AddDatabase("SHOP"));
            throw sentinel;
        }));
        builder.AddDatabase("shop", database =>
        {
            retained = database;
            database.Name.ShouldBe(new DatabaseName("shop"));
            database.Provisioning.ShouldBe(GraphProvisioningMode.Apply);
            Should.Throw<ArgumentOutOfRangeException>(() => database.Provisioning = (GraphProvisioningMode)2);
            Should.Throw<ArgumentNullException>(() => database.Script(null!));
            database.Script((_, _) => Statements()).ShouldBeSameAs(database);
        }).ShouldBeSameAs(builder);
        Should.Throw<InvalidOperationException>(() => builder.AddDatabase("Shop"));
        await using var engine = await builder.BuildAsync(TestTimeout.Token());

        // Assert
        failure.ShouldBeSameAs(sentinel);
        engine.DeclaredDatabases.ShouldHaveSingleItem().ShouldBe(retained!.Name);
        Should.Throw<InvalidOperationException>(() => retained.Provisioning = GraphProvisioningMode.Verify);
        Should.Throw<InvalidOperationException>(() => retained.Script((_, _) => Statements()));
        Should.Throw<InvalidOperationException>(() => builder.AddDatabase("later"));
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Each callback sees the preceding commits and the next start has no work")]
    public async Task BuildAsync_OrderedScripts_ShouldBorrowSeparateSessionsAndReportOnlyAppliedWork()
    {
        // Arrange
        using var events = new EventSourceRecorder(GraphDatabaseEventSource.Log, EventLevel.Informational);
        var token = TestTimeout.Token();
        var calls = new List<string>();
        long start = 0;
        GraphDatabaseSession? first = null;
        string[] statements = ["INSERT (:Item {price: 42})", "MATCH (n:Item) RETURN n.price"];
        GraphDatabaseEngineBuilder Configure() => Builder().AddDatabase("shop", database => database
            .Script(async (reader, cancellation) =>
            {
                cancellation.ShouldBe(token);
                calls.Add("data");
                start = reader.Database.DataStorage.WriteAheadJournal.LastLsn;
                first = reader;
                reader.Actor.ShouldBe(GraphSchemaActor.Session);
                var rows = await GraphStatements.RowsAsync(reader, "SHOW LABELS", cancellation);
                if (rows.Count != 0) { return []; }
                reader.Database.BeforeSnapshotPinRelease = _ => statements[1] = "DROP LABEL Missing";
                return statements;
            })
            .Script(async (reader, cancellation) =>
            {
                calls.Add("schema");
                reader.ShouldNotBeSameAs(first);
                var closed = await Should.ThrowAsync<DatabaseException>(async () => await first!.ExecuteAsync("RETURN 0"));
                closed.Message.ShouldBe("The session is closed.");
                (await GraphStatements.RowsAsync(reader, "MATCH (n:Item) RETURN n.price", cancellation))
                    .ShouldHaveSingleItem()[0].ShouldBe(42L);
                var rows = await GraphStatements.RowsAsync(reader, "SHOW INDEXES", cancellation);
                return rows.Count == 0 ? ["CREATE INDEX prices FOR (n:Item) ON (n.price)"] : [];
            })).AddDatabase("audit", database => database.Script((_, _) =>
            {
                calls.Add("audit");
                return Statements();
            }));

        // Act
        await using (var engine = await Configure().BuildAsync(token))
        {
            statements[1].ShouldBe("DROP LABEL Missing");
        }
        await using var again = await Configure().BuildAsync(token);
        var reopened = await again.OpenDatabaseAsync("shop", token);

        // Assert
        calls.ShouldBe(["data", "schema", "audit", "data", "schema", "audit"]);
        reopened.DataStorage.WriteAheadJournal.LastLsn.ShouldBe(start);
        var applied = events.Events.Where(e => e.EventId == 20).ShouldHaveSingleItem();
        applied.EventName.ShouldBe("DatabaseProvisioned");
        applied.PayloadNames.ShouldBe(["engine", "database", "statements"]);
        applied.Payload!.ToArray().ShouldBe(new object?[] { "inventory", "shop", 3 });
        events.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Invalid script results fail before the first statement")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("no-list")]
    public async Task BuildAsync_InvalidList_ShouldRunNothing(string? entry)
    {
        // Arrange
        var builder = Builder().AddDatabase("shop", database => database.Script((_, _) =>
            entry == "no-list" ? ValueTask.FromResult<IReadOnlyList<string>>(null!) : Statements("CREATE LABEL Wrong", entry!)));

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync(TestTimeout.Token()));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03018");
        await using var retry = await Builder().BuildAsync(TestTimeout.Token());
        await using var reader = await (await retry.OpenDatabaseAsync("shop")).CreateSessionAsync();
        (await GraphStatements.RowsAsync(reader, "SHOW LABELS")).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A callback failure leaves no engine or borrowed session running")]
    public async Task BuildAsync_CallbackFailure_ShouldPreserveException()
    {
        // Arrange
        var sentinel = DatabaseException.CreateGraphFailure("CG03003", "supplier failed");
        GraphDatabaseSession? reader = null;
        var builder = Builder().AddDatabase("shop", database => database.Script((session, _) =>
        {
            reader = session;
            Should.Throw<InvalidOperationException>(() => database.Script((_, _) => Statements()));
            Should.Throw<InvalidOperationException>(() => database.Provisioning = GraphProvisioningMode.Verify);
            throw sentinel;
        }));

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync(TestTimeout.Token()));

        // Assert
        error.ShouldBeSameAs(sentinel);
        reader.ShouldNotBeNull().Database.Engine.State.ShouldBe(EngineState.Disposed);
        reader!.State.ShouldBe(SessionState.Closed);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement numbers span callbacks and earlier commits survive a later refusal")]
    public async Task BuildAsync_FailedStatement_ShouldPreserveDiagnosticsAndResumeFromCommittedWork()
    {
        // Arrange
        string prefix = "DROP LABEL \"".PadRight(199, 'p');
        string failure = prefix + "😀\"";
        int calls = 0;
        GraphDatabaseEngineBuilder Configure() => Builder().AddDatabase("shop", database => database
            .Script(async (reader, token) =>
            {
                calls++;
                var rows = await GraphStatements.RowsAsync(reader, "SHOW LABELS", token);
                return rows.Count == 0 ? ["CREATE LABEL Kept"] : [];
            })
            .Script((_, _) => calls == 1
                ? Statements("RETURN 1", failure, "CREATE LABEL Later")
                : Statements("CREATE LABEL Later")));

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await Configure().BuildAsync(TestTimeout.Token()));

        // Assert
        error.ShouldBeOfType<DatabaseException>();
        var cause = error.InnerException.ShouldBeOfType<DatabaseException>();
        error.Diagnostics.ShouldBe(cause.Diagnostics);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG01002");
        error.Message.ShouldContain("Graph engine 'inventory', database 'shop', statement 3");
        error.Message.ShouldContain(cause.Message);
        error.Message.ShouldEndWith(prefix);
        await using (var check = await Builder().BuildAsync(TestTimeout.Token()))
        {
            await using var session = await (await check.OpenDatabaseAsync("shop")).CreateSessionAsync();
            (await GraphStatements.RowsAsync(session, "SHOW LABELS")).ShouldHaveSingleItem()[2].ShouldBe("Kept");
        }
        await using var retry = await Configure().BuildAsync(TestTimeout.Token());
        await using var reader = await (await retry.OpenDatabaseAsync("shop")).CreateSessionAsync();
        (await GraphStatements.RowsAsync(reader, "SHOW LABELS")).Select(row => row[2]).ShouldBe(["Kept", "Later"]);
        calls.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Transaction control cannot span provisioning statements")]
    public async Task BuildAsync_TransactionLeftOpen_ShouldRollBackAndRefuse()
    {
        // Arrange
        int rollbacks = 0;
        var builder = Builder().AddDatabase("shop", database => database.Script((reader, _) =>
        {
            reader.Database.BeforeTransactionEndAsync = () => { rollbacks++; return default; };
            return Statements("START TRANSACTION", "INSERT (:Item)");
        }));

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync(TestTimeout.Token()));

        // Assert
        rollbacks.ShouldBe(1);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03018");
        error.Message.ShouldContain("START TRANSACTION");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Cancellation after a commit stops the next statement")]
    public async Task BuildAsync_CancelBetweenStatements_ShouldLeaveOnlyFirstCommit()
    {
        // Arrange
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var builder = Builder().AddDatabase("shop", database => database.Script((reader, _) =>
        {
            reader.Database.BeforeSnapshotPinRelease = _ => cancel.Cancel();
            return Statements("CREATE LABEL Kept", "CREATE LABEL Later");
        }));

        // Act
        var error = await Should.ThrowAsync<OperationCanceledException>(async () => await builder.BuildAsync(cancel.Token));

        // Assert
        error.CancellationToken.ShouldBe(cancel.Token);
        await using var engine = await Builder().BuildAsync(TestTimeout.Token());
        await using var session = await (await engine.OpenDatabaseAsync("shop")).CreateSessionAsync();
        (await GraphStatements.RowsAsync(session, "SHOW LABELS")).ShouldHaveSingleItem()[2].ShouldBe("Kept");
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Verify leaves missing and unfinished databases alone")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_VerifyUnavailable_ShouldLeaveFilesAlone(bool unfinished)
    {
        // Arrange
        string directory = Path.Combine(_root, "shop");
        string primary = Path.Combine(directory, "graph.dat");
        if (unfinished)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(primary, [0]);
        }
        var builder = Builder().AddDatabase("shop", database => database.Provisioning = GraphProvisioningMode.Verify);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync(TestTimeout.Token()));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03016");
        var cause = error.InnerException.ShouldBeOfType<DatabaseNotFoundException>();
        cause.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(unfinished ? "CG06018" : "CK03002");
        error.Message.ShouldBe("Graph engine 'inventory' cannot verify database 'shop'. " + (unfinished
            ? "Creation did not finish. Verify mode cannot finish it. Declare the database in Apply mode to complete creation."
            : "The database does not exist. Verify mode does not create it. Create it first or declare it in Apply mode."));
        if (unfinished)
        {
            Directory.GetFiles(directory).ShouldBe([primary]);
            File.ReadAllBytes(primary).ShouldBe(new byte[] { 0 });
        }
        else { Directory.Exists(directory).ShouldBeFalse(); }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Verify passes on the remedy for a journal without data (#2275)")]
    public async Task BuildAsync_VerifyOrphanJournal_ShouldKeepOpenAdvice()
    {
        // Arrange
        string directory = Directory.CreateDirectory(Path.Combine(_root, "shop")).FullName;
        string journal = Path.Combine(directory, "graph.log");
        File.WriteAllBytes(journal, [1]);
        var builder = Builder().AddDatabase("shop", database => database.Provisioning = GraphProvisioningMode.Verify);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync(TestTimeout.Token()));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03016");
        var cause = error.InnerException.ShouldBeOfType<DatabaseNotFoundException>();
        cause.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK06004");
        cause.Message.ShouldBe("Database 'shop' has files without a data file. If the database was being dropped, " +
            "finish with DropDatabaseAsync on an engine that does not declare the database. Otherwise preserve " +
            "the files and restore the complete set from backup.");
        error.Message.ShouldBe("Graph engine 'inventory' cannot verify database 'shop'. " + cause.Message);
        Directory.GetFiles(directory).ShouldBe([journal]);
        File.ReadAllBytes(journal).ShouldBe(new byte[] { 1 });
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Verify quotes the start of pending work and accepts an empty result")]
    public async Task BuildAsync_VerifyPending_ShouldReportCountAndFirstStatement()
    {
        // Arrange
        await using (var initial = await Builder().AddDatabase("shop").BuildAsync(TestTimeout.Token())) { }
        var builder = Builder().AddDatabase("shop", database =>
        {
            database.Provisioning = GraphProvisioningMode.Verify;
            database.Script((_, _) => Statements("CREATE LABEL " + new string('n', 300), "RETURN 2"));
        });

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync(TestTimeout.Token()));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03017");
        error.Message.ShouldContain("2 pending");
        error.Message.ShouldContain("'CREATE LABEL " + new string('n', 187) + "'");
        await using var retry = await Builder().AddDatabase("shop", database =>
        {
            database.Provisioning = GraphProvisioningMode.Verify;
            database.Script(async (reader, token) =>
            {
                (await GraphStatements.RowsAsync(reader, "SHOW LABELS", token)).ShouldBeEmpty();
                return [];
            });
        }).BuildAsync(TestTimeout.Token());
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Only the declaration can exceed the work limit and memory stays bounded")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_Budgets_ShouldExemptOnlyDeclarationWork(bool memory)
    {
        // Arrange
        const string statement = "ALTER CURRENT GRAPH TYPE SET {(:Item => {price :: INT64})}";
        var builder = Builder();
        builder.Options.QueryWorkBudget = memory ? 1000 : 1;
        builder.Options.QueryMemoryBudget = memory ? 256 : 1_000_000;
        string code = memory ? "CG05020" : "CG05004";
        builder.AddDatabase("shop", database => database.Script(async (reader, token) =>
        {
            var live = await Should.ThrowAsync<DatabaseException>(async () => await reader.ExecuteAsync(statement, cancellationToken: token));
            live.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
            return [statement];
        }));

        // Act / Assert
        if (memory)
        {
            var error = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync(TestTimeout.Token()));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
            error.InnerException.ShouldNotBeNull().ShouldBeAssignableTo<DatabaseException>();
        }
        else
        {
            await using var engine = await builder.BuildAsync(TestTimeout.Token());
            await using var live = await (await engine.OpenDatabaseAsync("shop")).CreateSessionAsync();
            var error = await Should.ThrowAsync<DatabaseException>(async () => await live.ExecuteAsync(statement));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        }
    }
}
