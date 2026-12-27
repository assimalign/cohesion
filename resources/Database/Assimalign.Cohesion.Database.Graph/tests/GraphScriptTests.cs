using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphDatabaseEventSourceCollection))]
public sealed class GraphScriptTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "graph-script-" + Guid.NewGuid().ToString("N"));

    public GraphScriptTests(ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); }
    }

    private GraphDatabaseEngineBuilder Builder(string? root = null)
    {
        var builder = GraphDatabaseEngine.CreateBuilder("inventory");
        builder.Options.RootPath = root ?? _root;
        return builder;
    }

    private ValueTask<GraphDatabaseEngine> StartAsync(Action<GraphDatabaseBuilder> configure)
        => Builder().AddDatabase("shop", configure).BuildAsync(TestTimeout.Token());

    private static ValueTask<IReadOnlyList<string>> Statements(params string[] statements)
        => ValueTask.FromResult<IReadOnlyList<string>>(statements);

    private static async Task<List<object?[]>> RowsAsync(GraphDatabaseEngine engine, string query, string database = "shop")
    {
        await using var session = await (await engine.OpenDatabaseAsync(database)).CreateSessionAsync();
        return await GraphStatements.RowsAsync(session, query);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A removed script stays recorded and only new names run or raise events")]
    public async Task BuildAsync_Restart_ShouldRememberNamesAndReportOnlyAppliedWork()
    {
        // Arrange
        using var events = new EventSourceRecorder(GraphDatabaseEventSource.Log, EventLevel.Informational);
        static void Seed(GraphDatabaseBuilder database) => database.Script("Fill", "INSERT (:Item {n: 1})");
        static void More(GraphDatabaseBuilder database) => database.Script("fill", "INSERT (:Item {n: 2})");

        // Act
        await using (var first = await StartAsync(Seed)) { }
        await using (var second = await StartAsync(Seed)) { }
        await using (var verified = await StartAsync(database =>
        {
            database.Provisioning = GraphProvisioningMode.Verify;
            Seed(database);
        })) { }
        await using (var added = await StartAsync(database => { Seed(database); More(database); })) { }
        await using (var removed = await StartAsync(More)) { }
        await using var restored = await StartAsync(Seed);

        // Assert
        (await RowsAsync(restored, "MATCH (n:Item) RETURN n.n ORDER BY n.n")).Select(row => row[0]).ShouldBe(new object?[] { 1L, 2L });
        var applied = events.Events.Where(e => e.EventId == 21).ToArray();
        applied.Select(e => e.EventName).ShouldBe(["ScriptApplied", "ScriptApplied"]);
        applied[0].PayloadNames.ShouldBe(["engine", "database", "script"]);
        applied[0].Payload!.ToArray().ShouldBe(new object?[] { "inventory", "shop", "Fill" });
        applied[1].Payload!.ToArray().ShouldBe(new object?[] { "inventory", "shop", "fill" });
        events.Events.Where(e => e.EventId == 20).Select(e => e.Payload![2]).ShouldBe(new object?[] { 1, 1 });
        events.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Named statements run between callbacks and their names belong to one database")]
    public async Task BuildAsync_Interleaved_ShouldSeeEarlierWorkAndCountEachStatement()
    {
        // Arrange
        using var events = new EventSourceRecorder(GraphDatabaseEventSource.Log, EventLevel.Informational);
        var builder = Builder()
            .AddDatabase("shop", database => database
                .Script((_, _) => Statements("INSERT (:Item {n: 6})"))
                .Script("seed", "MATCH (n:Item) SET n.n = n.n + 1 RETURN n.n")
                .Script(async (session, token) =>
                {
                    (await GraphStatements.RowsAsync(session, "MATCH (n:Item) RETURN n.n", token)).ShouldHaveSingleItem()[0].ShouldBe(7L);
                    return ["MATCH (n:Item) SET n.done = true"];
                }))
            .AddDatabase("audit", database => database.Script("seed", "INSERT (:Log)"));

        // Act
        await using var engine = await builder.BuildAsync(TestTimeout.Token());

        // Assert
        (await RowsAsync(engine, "MATCH (n:Item) RETURN n.done")).ShouldHaveSingleItem()[0].ShouldBe(true);
        (await RowsAsync(engine, "MATCH (n:Log) RETURN n", "audit")).Count.ShouldBe(1);
        events.Events.Where(e => e.EventId == 20).Select(e => e.Payload![2]).ShouldBe(new object?[] { 3, 1 });
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A failed callback counts applied named statements and skips recorded ones")]
    public async Task BuildAsync_CallbackFailure_ShouldCountOnlyExecutedStatements()
    {
        // Arrange
        static void Configure(GraphDatabaseBuilder database) => database
            .Script("read", "RETURN 7")
            .Script((_, _) => Statements("DROP LABEL Missing"));

        // Act
        var first = await Should.ThrowAsync<DatabaseException>(async () => await StartAsync(Configure));
        var second = await Should.ThrowAsync<DatabaseException>(async () => await StartAsync(Configure));

        // Assert
        first.Message.ShouldContain("statement 2 failed");
        second.Message.ShouldContain("statement 1 failed");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Verify requires each declared principal as it is declared, and a build that a script stops stores none")]
    public async Task BuildAsync_ChangedPrincipal_ShouldBeStoredOnlyInApplyMode()
    {
        // Arrange
        ValueTask<GraphDatabaseEngine> DeclareAsync(GraphProvisioningMode mode, DatabaseRole role, string label = "Item") => StartAsync(database =>
        {
            database.Provisioning = mode;
            database.AddPrincipal("app", role, principal => principal.FromExternal("https://id.example", "svc-app"));
            database.Script("seed", $"INSERT (:{label})");
        });
        await using (await DeclareAsync(GraphProvisioningMode.Apply, DatabaseRole.Reader)) { }

        // Act
        var stopped = await Should.ThrowAsync<DatabaseException>(async () => await DeclareAsync(GraphProvisioningMode.Apply, DatabaseRole.Owner, "Other"));
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await DeclareAsync(GraphProvisioningMode.Verify, DatabaseRole.Owner));

        // Assert: the role is still the first one.
        stopped.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03019");
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03017");
        failure.Message.ShouldBe("Graph engine 'inventory' cannot verify database 'shop'. The declared principal 'app' is not stored as it is declared. "
            + "Verify mode does not store it. Declare the database in Apply mode first.");
        await using var verified = await DeclareAsync(GraphProvisioningMode.Verify, DatabaseRole.Reader);
        verified.State.ShouldBe(EngineState.Running);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Verify requires the stored password of a declared principal and does not replace it")]
    public async Task BuildAsync_ChangedPassword_ShouldBeRefusedInVerifyMode()
    {
        // Arrange
        ValueTask<GraphDatabaseEngine> DeclareAsync(GraphProvisioningMode mode, string password) => StartAsync(database =>
        {
            database.Provisioning = mode;
            database.AddPrincipal("app", DatabaseRole.Owner, principal => principal.FromPassword(password));
        });
        await using (await DeclareAsync(GraphProvisioningMode.Apply, "the first password")) { }

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await DeclareAsync(GraphProvisioningMode.Verify, "another password"));

        // Assert: the first password is still the stored one.
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03017");
        failure.Message.ShouldBe("Graph engine 'inventory' cannot verify database 'shop'. The declared principal 'app' is not stored as it is declared. "
            + "Verify mode does not store it. Declare the database in Apply mode first.");
        await using var verified = await DeclareAsync(GraphProvisioningMode.Verify, "the first password");
        verified.State.ShouldBe(EngineState.Running);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A read-only script has a record and no SHOW surface lists it")]
    public async Task BuildAsync_ReadOnly_ShouldHideRecordFromCatalogStatements()
    {
        // Arrange
        static void Read(GraphDatabaseBuilder database) => database.Script("read", "RETURN 1 AS answer");
        await using (var first = await StartAsync(Read)) { }

        // Act
        await using var engine = await StartAsync(database =>
        {
            database.Provisioning = GraphProvisioningMode.Verify;
            Read(database);
        });

        // Assert
        foreach (string surface in GraphCatalogIntrospectionTests.Subjects.Append("CONSTRAINTS").Append("CURRENT GRAPH TYPE"))
        {
            (await RowsAsync(engine, "SHOW " + surface)).ShouldBeEmpty();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A rejected write keeps its cause and can be corrected under the same name")]
    public async Task BuildAsync_FailedStatement_ShouldRollBackAndAllowCorrection()
    {
        // Arrange
        const string invalid = "INSERT (:Item {n: 1}), (:Item {n: 'bad'})";
        await using (var first = await StartAsync(database => database.Script((_, _) =>
            Statements("ALTER CURRENT GRAPH TYPE SET {(:Item => {n :: INT32})}")))) { }

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await StartAsync(database => database.Script("load", invalid)));
        await using var corrected = await StartAsync(database => database.Script("load", "INSERT (:Item {n: 2})"));

        // Assert
        var cause = failure.InnerException.ShouldBeAssignableTo<DatabaseException>();
        failure.Diagnostics.ShouldBe(cause!.Diagnostics);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        failure.Message.ShouldBe($"Graph engine 'inventory', database 'shop', script 'load' failed. {cause.Message} Statement: {invalid}");
        _output.WriteLine(failure.Message);
        (await RowsAsync(corrected, "MATCH (n:Item) RETURN n.n")).ShouldHaveSingleItem()[0].ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A script failure quotes a complete prefix without splitting a surrogate pair")]
    public async Task BuildAsync_LongStatement_ShouldShortenOnlyTheStatement()
    {
        // Arrange
        string prefix = "DROP LABEL Missing /*".PadRight(199, 'x');
        string text = prefix + "😀 tail */";

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await StartAsync(database => database.Script("remove", text)));

        // Assert
        var cause = failure.InnerException.ShouldBeAssignableTo<DatabaseException>();
        failure.Message.ShouldBe($"Graph engine 'inventory', database 'shop', script 'remove' failed. {cause!.Message} Statement: {prefix}");
        failure.Diagnostics.ShouldBe(cause.Diagnostics);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A changed script blocks earlier registrations even in Verify")]
    public async Task BuildAsync_ChangedText_ShouldCheckAllRecordsBeforeCallbacksAndPendingWork()
    {
        // Arrange
        await using (var first = await StartAsync(database => database.Script("seed", "INSERT (:Item)"))) { }
        int asked = 0;
        GraphDatabaseEngineBuilder Changed(GraphProvisioningMode mode) => Builder().AddDatabase("shop", database =>
        {
            database.Provisioning = mode;
            database.Script((_, _) => { asked++; return Statements(); })
                .Script("pending", "INSERT (:Other)")
                .Script("seed", "INSERT (:Changed)");
        });

        // Act
        var apply = await Should.ThrowAsync<DatabaseException>(async () => await Changed(GraphProvisioningMode.Apply).BuildAsync());
        var verify = await Should.ThrowAsync<DatabaseException>(async () => await Changed(GraphProvisioningMode.Verify).BuildAsync());

        // Assert
        asked.ShouldBe(0);
        apply.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03019");
        verify.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03019");
        verify.Message.ShouldBe(apply.Message);
        apply.Message.ShouldContain("script 'seed' already ran with different text. Register the new statement under a new name.");
        _output.WriteLine(apply.Message);
        await using var engine = await Builder().BuildAsync();
        (await RowsAsync(engine, "MATCH (n) RETURN n")).Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - The script digest ignores line endings but keeps spaces and comments")]
    public async Task BuildAsync_LineEndings_ShouldNormalizeOnlyCarriageReturns()
    {
        // Arrange
        ValueTask<GraphDatabaseEngine> RunAsync(string text) => StartAsync(database => database.Script("seed", text));

        // Act
        await using (var first = await RunAsync("INSERT\r\n(:Item)")) { }
        await using (var lf = await RunAsync("INSERT\n(:Item)")) { }
        await using (var cr = await RunAsync("INSERT\r(:Item)"))
        {
            (await RowsAsync(cr, "MATCH (n:Item) RETURN n")).Count.ShouldBe(1);
        }

        // Assert
        foreach (string text in new[] { "INSERT \n(:Item)", "INSERT\n(:Item) /* first */" })
        {
            var changed = await Should.ThrowAsync<DatabaseException>(async () => await RunAsync(text));
            changed.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03019");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Verify stops at a pending script and names it without running it")]
    public async Task BuildAsync_Verify_ShouldStopAtFirstPendingName()
    {
        // Arrange
        await using (var first = await StartAsync(_ => { })) { }
        var calls = new List<int>();

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await StartAsync(database =>
        {
            database.Provisioning = GraphProvisioningMode.Verify;
            database.Script((_, _) => { calls.Add(1); return Statements(); })
                .Script("load", "INSERT (:Item)")
                .Script((_, _) => { calls.Add(2); return Statements(); });
        }));

        // Assert
        calls.ShouldBe([1]);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03017");
        failure.Message.ShouldContain("script 'load' has not run");
        _output.WriteLine(failure.Message);
        await using var engine = await Builder().BuildAsync();
        (await RowsAsync(engine, "SHOW LABELS")).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Script names and bodies are checked before registration and freeze with the builder")]
    public async Task Script_InvalidRegistration_ShouldRefuseAtCall()
    {
        // Arrange
        var builder = Builder();
        GraphDatabaseBuilder? retained = null;
        string longest = new('a', 128);

        // Act
        builder.AddDatabase("shop", database =>
        {
            retained = database;
            database.Script("seed", "RETURN 1").ShouldBeSameAs(database);
            database.Script(longest, "RETURN 2");
            Check(Should.Throw<ArgumentNullException>(() => database.Script(null!, "RETURN 3")), "name");
            Check(Should.Throw<ArgumentException>(() => database.Script("", "RETURN 4")), "name");
            Check(Should.Throw<ArgumentException>(() => database.Script(" ", "RETURN 5")), "name");
            Check(Should.Throw<ArgumentException>(() => database.Script(longest + "b", "RETURN 6")), "name", longest + "b");
            Check(Should.Throw<ArgumentException>(() => database.Script("seed", "RETURN 7")), "name", "seed");
            Check(Should.Throw<ArgumentNullException>(() => database.Script("null", null!)), "gql", "null");
            Check(Should.Throw<ArgumentException>(() => database.Script("empty", "")), "gql", "empty");
            Check(Should.Throw<ArgumentException>(() => database.Script("blank", "\t")), "gql", "blank");
        });
        await using var built = await builder.BuildAsync(TestTimeout.Token());

        // Assert
        var late = Should.Throw<InvalidOperationException>(() => retained!.Script("late", "RETURN 8"));
        _output.WriteLine(late.Message);

        void Check(ArgumentException error, string parameter, string? name = null)
        {
            error.ParamName.ShouldBe(parameter);
            if (name is not null) { error.Message.ShouldContain(name); }
            _output.WriteLine(error.Message);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - A bad script in the last database refuses the build before composition")]
    [InlineData("INSERT (", false)]
    [InlineData("RETURN 1; RETURN 2", false)]
    [InlineData("START TRANSACTION", true)]
    [InlineData("COMMIT", true)]
    [InlineData("ROLLBACK", true)]
    [InlineData("SAVEPOINT sp", true)]
    [InlineData("ROLLBACK TO sp", true)]
    [InlineData("RELEASE sp", true)]
    public async Task BuildAsync_InvalidStatement_ShouldRefuseAllDatabasesBeforeCreation(string text, bool transaction)
    {
        // Arrange
        var builder = Builder()
            .AddDatabase("shop", database => database.Script("first", "INSERT (:Item)"))
            .AddDatabase("audit", database => database.Script("last", text))
            .AddWorker(_ => throw new InvalidOperationException("A worker was created."));

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync(TestTimeout.Token()));

        // Assert
        Directory.Exists(_root).ShouldBeFalse();
        var cause = error.InnerException.ShouldBeAssignableTo<DatabaseException>();
        error.Diagnostics.ShouldBe(cause!.Diagnostics);
        error.Message.ShouldBe($"Graph engine 'inventory', database 'audit', script 'last' failed. {cause.Message} Statement: {text}");
        _output.WriteLine(error.Message);
        if (transaction) { error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03018"); }
        else { cause.ShouldBeOfType<DatabaseParseException>(); }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A script may edit owned definitions and keeps the owners of changed elements")]
    public async Task BuildAsync_Authority_ShouldSeparatePermissionFromOwnership()
    {
        // Arrange
        const string dropIndex = "DROP INDEX prices";
        const string dropConstraint = "DROP CONSTRAINT required_code";
        const string alter = "ALTER CURRENT GRAPH TYPE ALTER {(:Item => {p :: INT32}), (:Item)-[:R => {p :: INT64}]->(:Item)}";
        const string local = "ALTER CURRENT GRAPH TYPE ALTER {(:Local =>)}";
        await using (var first = await StartAsync(database => database.Script((_, _) => Statements(
            "ALTER CURRENT GRAPH TYPE SET {(:Item =>), (:Item)-[:R =>]->(:Item)}",
            "CREATE INDEX prices FOR (n:Item) ON (n.p)",
            "CREATE CONSTRAINT required_code FOR (n:Item) REQUIRE n.code IS NOT NULL"))))
        {
            await using var live = await (await first.OpenDatabaseAsync("shop")).CreateSessionAsync();
            foreach (string text in new[] { dropIndex, dropConstraint, alter })
            {
                await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await live.ExecuteAsync(text));
            }
            await live.ExecuteAsync("ALTER CURRENT GRAPH TYPE ADD {(:Local =>)}");
        }

        // Act
        await using (var scripted = await StartAsync(database => database
            .Script("drop prices", dropIndex)
            .Script("drop required", dropConstraint)
            .Script("change", alter)
            .Script("leave", local)
            .Script("new", "ALTER CURRENT GRAPH TYPE ADD {(:Extra =>), (:Local)-[:S =>]->(:Extra)}")
            .Script("index", "CREATE INDEX prices FOR (n:Item) ON (n.p)")
            .Script("required", "CREATE CONSTRAINT required_code FOR (n:Item) REQUIRE n.code IS NOT NULL")))
        {
            var rows = await RowsAsync(scripted, "SHOW OBJECT OWNERSHIP");
            rows.Count.ShouldBe(7);
            foreach (var row in rows)
            {
                bool owned = row[5] is "Item" or "R";
                row[6].ShouldBe(owned ? "Schema" : "Adhoc");
                row[7].ShouldBe(owned ? "shop" : null);
            }
            rows.Select(row => (string)row[5]!).Order().ShouldBe(new[] { "Item", "R", "Local", "Extra", "S", "prices", "required_code" }.Order());
        }
        await using var declared = await StartAsync(database => database.Script((_, _) => Statements(
            dropIndex, dropConstraint, local, "ALTER CURRENT GRAPH TYPE ALTER {(:Item => {p :: INT64})}",
            "CREATE INDEX owned FOR (n:Item) ON (n.p)",
            "CREATE CONSTRAINT rule FOR (n:Item) REQUIRE n.id IS NOT NULL")));

        // Assert
        var owners = await RowsAsync(declared, "SHOW OBJECT OWNERSHIP");
        owners.Where(row => Equals(row[6], "Schema")).Select(row => (string)row[5]!).Order()
            .ShouldBe(new[] { "Item", "R", "Local", "owned", "rule" }.Order());
        await using var liveAgain = await (await declared.OpenDatabaseAsync("shop")).CreateSessionAsync();
        await liveAgain.ExecuteAsync("ALTER CURRENT GRAPH TYPE ALTER {(:Extra => {x :: STRING})}");
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await liveAgain.ExecuteAsync("DROP INDEX owned"));
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A script SET keeps owners separate for a node and edge with the same name")]
    public async Task BuildAsync_MixedSet_ShouldRetainOwnershipByKindAndName()
    {
        // Arrange
        await using (var first = await StartAsync(database =>
            database.Script((_, _) => Statements("ALTER CURRENT GRAPH TYPE SET {(:N =>)}"))))
        {
            await using var live = await (await first.OpenDatabaseAsync("shop")).CreateSessionAsync();
            await live.ExecuteAsync("ALTER CURRENT GRAPH TYPE ADD {(:N)-[:N =>]->(:N)}");
        }

        // Act
        await using var engine = await StartAsync(database => database.Script("replace",
            "ALTER CURRENT GRAPH TYPE SET {(:N => {x :: INT32}), (:N)-[:N => {y :: INT64}]->(:N), (:M =>)}"));

        // Assert
        var rows = await RowsAsync(engine, "SHOW OBJECT OWNERSHIP");
        rows.Count.ShouldBe(3);
        rows.Single(row => row[4] is "NODE TYPE" && row[5] is "N")[6].ShouldBe("Schema");
        rows.Single(row => row[4] is "EDGE TYPE" && row[5] is "N")[6].ShouldBe("Adhoc");
        rows.Single(row => row[5] is "M")[6].ShouldBe("Adhoc");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A named script has no work limit and must still fit the memory limit")]
    public async Task BuildAsync_Budgets_ShouldExemptOnlyWork()
    {
        // Arrange
        const string text = "ALTER CURRENT GRAPH TYPE SET {(:Item => {price :: INT64})}";
        var small = Builder().AddDatabase("shop", database => database.Script("define", text));
        small.Options.QueryMemoryBudget = 256;
        var retry = Builder().AddDatabase("shop", database => database.Script("define", text));
        retry.Options.QueryWorkBudget = 1;

        // Act
        var memory = await Should.ThrowAsync<DatabaseException>(async () => await small.BuildAsync(TestTimeout.Token()));
        await using (var engine = await retry.BuildAsync(TestTimeout.Token()))
        {
            await using var live = await (await engine.OpenDatabaseAsync("shop")).CreateSessionAsync();
            var work = await Should.ThrowAsync<DatabaseException>(async () => await live.ExecuteAsync(text));
            work.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05004");
        }

        // Assert
        memory.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05020");
        await using var reopened = await Builder().BuildAsync();
        (await RowsAsync(reopened, "SHOW CURRENT GRAPH TYPE")).Count.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - A fault saving the script record rolls back the statement")]
    [InlineData("INSERT (:Item)", "MATCH (n:Item) RETURN n")]
    [InlineData("CREATE INDEX prices FOR (n:Item) ON (n.price)", "SHOW INDEXES")]
    [InlineData("ALTER CURRENT GRAPH TYPE ADD {(:Item =>)}", "SHOW CURRENT GRAPH TYPE")]
    public async Task BuildAsync_SaveFailure_ShouldRollBackBothChanges(string text, string query)
    {
        // Arrange
        var fault = DatabaseException.CreateGraphFailure("CG03018", "Script record fault.");
        var builder = Builder().AddDatabase("shop", database => database
            .Script((reader, _) =>
            {
                reader.Database.Catalog.AfterScriptSaved = () => throw fault;
                return Statements();
            })
            .Script("save", text));

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync(TestTimeout.Token()));
        await using var reopened = await StartAsync(database => database.Script("save", "RETURN 1"));

        // Assert
        failure.InnerException.ShouldBeSameAs(fault);
        (await RowsAsync(reopened, query)).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Crash recovery sees the script and its record on the same side of the commit")]
    [InlineData("INSERT (:Item {n: 7})", "MATCH (n:Item) RETURN n.n")]
    [InlineData("CREATE INDEX by_n FOR (n:Item) ON (n.n)", "SHOW INDEXES")]
    [InlineData("ALTER CURRENT GRAPH TYPE SET {(:Item => {n :: INT32})}", "SHOW CURRENT GRAPH TYPE")]
    public async Task BuildAsync_CrashImages_ShouldRecoverBothOrNeither(string text, string query)
    {
        // Arrange
        var before = Path.Combine(_root, "before");
        var after = Path.Combine(_root, "after");
        void Copy(GraphDatabase database, string target)
        {
            database.DataStorage.WriteAheadJournal.Flush(forceDurable: true);
            Directory.CreateDirectory(Path.Combine(target, "shop"));
            foreach (string file in new[] { "graph.dat", "graph.log", "graph.bak" })
            {
                using var input = HeldFile.Open(Path.Combine(_root, "shop", file));
                using var output = File.Create(Path.Combine(target, "shop", file));
                input.CopyTo(output);
            }
        }
        GraphDatabaseEngineBuilder Verify(string path) => Builder(path).AddDatabase("shop", database =>
        {
            database.Provisioning = GraphProvisioningMode.Verify;
            database.Script("save", text);
        });

        // Act
        await using (var original = await StartAsync(database => database
            .Script((reader, _) =>
            {
                reader.Database.Catalog.AfterScriptSaved = () => Copy(reader.Database, before);
                return Statements();
            })
            .Script("save", text)
            .Script((reader, _) => { Copy(reader.Database, after); return Statements(); }))) { }

        // Assert
        var missing = await Should.ThrowAsync<DatabaseException>(async () => await Verify(before).BuildAsync());
        missing.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03017");
        await using var pending = await Builder(before).BuildAsync();
        (await RowsAsync(pending, query)).ShouldBeEmpty();
        await using var applied = await Verify(after).BuildAsync();
        (await RowsAsync(applied, query)).Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Catalog kind 9 contains the private identity, script name and raw SHA-256")]
    public void Encode_Script_ShouldRoundTripAndRefuseMalformedHashes()
    {
        // Arrange
        byte[] hash = SHA256.HashData("RETURN 42"u8);
        var record = new CatalogRecord(script: new GraphScriptRecord("load", hash));

        // Act
        var bytes = GraphCatalogCodec.Encode(record, new TransactionSequence(3));
        var decoded = GraphCatalogCodec.Decode(bytes);

        // Assert
        bytes[16].ShouldBe((byte)9);
        bytes[17].ShouldBe((byte)12);
        new Guid(bytes.AsSpan(18, 16)).ShouldBe(GraphCatalog.GraphTypeId);
        bytes[34..^32].ShouldBe(new byte[] { 4, 0, 0, 0, 108, 111, 97, 100 });
        bytes[^32..].ShouldBe(hash);
        decoded.Name.ShouldBe("load");
        decoded.Script!.Hash.ShouldBe(hash);
        foreach (var malformed in new[] { bytes[..^32], bytes[..^1], bytes.Append((byte)0).ToArray() })
        {
            Should.Throw<GraphCatalogException>(() => GraphCatalogCodec.Decode(malformed))
                .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06006");
        }
    }
}
