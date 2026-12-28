using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// The SQL engine builder provisions the databases it declares before its build returns (B1 of
/// the engine extensibility design, §5.2 and §5.3): the create, open and already-applied paths,
/// Verify mode, the refusals before and after the engine exists, the options snapshot, and the
/// declaration's ownership of its database. No test here references the hosting layer: this is
/// the embedded path.
/// </summary>
public sealed class SqlEngineProvisioningTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(
        Path.GetTempPath(),
        "cohesion-sql-provisioning",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            try
            {
                Directory.Delete(_rootPath, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: a declared database without a schema is only ensured to exist")]
    public async Task BuildAsync_DeclaredDatabaseWithoutSchema_ShouldOnlyEnsureItExists()
    {
        // Act
        await using var engine = await CreateBuilder("ensure").AddDatabase("scratch").BuildAsync();

        // Assert
        engine.TryGetDatabase("scratch", out SqlDatabase? scratch).ShouldBeTrue();
        scratch!.Catalog.Tables.ShouldBeEmpty();
        scratch.Catalog.Scripts.ShouldBeEmpty();
        engine.DeclaredDatabases.ShouldHaveSingleItem().Name.ToString().ShouldBe("scratch");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: embedded code provisions through BuildAsync, without the hosting layer")]
    public async Task BuildAsync_Embedded_ShouldReturnAnEngineWhoseDeclaredDatabaseIsOpen()
    {
        // Arrange
        var sql = SqlDatabaseEngine.CreateBuilder("local");
        sql.AddDatabase("sales", database => database.Script("orders", createOrders));

        // Act
        await using SqlDatabaseEngine engine = await sql.BuildAsync(TestTimeout.Token());
        SqlDatabase sales = await engine.OpenDatabaseAsync("sales", TestTimeout.Token());
        await using var session = await sales.CreateSessionAsync();
        await session.ExecuteAsync("INSERT INTO orders VALUES (1, 'embedded')");

        // Assert: open returns the database the build opened.
        engine.TryGetDatabase("sales", out SqlDatabase? open).ShouldBeTrue();
        open.ShouldBeSameAs(sales);
        (await CountAsync(session, "orders")).ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Verify requires a receipt for each declared script")]
    public async Task BuildAsync_UnappliedScript_ShouldReportMissingReceipt()
    {
        // Arrange
        await using (var applied = await CreateBuilder("verify").AddDatabase("sales").BuildAsync())
        {
        }

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(async () => await CreateBuilder("verify")
            .AddDatabase("sales", database =>
            {
                database.Provisioning = SqlProvisioningMode.Verify;
                database.Script("functions", "CREATE FUNCTION answer() RETURNS INT RETURN 42");
            })
            .BuildAsync());

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03202");
        failure.Message.ShouldContain("functions");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Verify requires each declared principal as it is declared, and a build that a script stops stores none")]
    public async Task BuildAsync_ChangedPrincipal_ShouldBeStoredOnlyInApplyMode()
    {
        // Arrange
        SqlDatabaseEngineBuilder Declare(SqlProvisioningMode mode, DatabaseRole role, string table = "orders") => CreateBuilder("verify")
            .AddDatabase("sales", database =>
            {
                database.Provisioning = mode;
                database.AddPrincipal("app", role, principal => principal.FromExternal("https://id.example", "svc-app"));
                database.Script("tables", $"CREATE TABLE {table} (id INT PRIMARY KEY)");
            });
        await using (await Declare(SqlProvisioningMode.Apply, DatabaseRole.Reader).BuildAsync())
        {
        }

        // Act
        await Should.ThrowAsync<SqlScriptException>(async () => await Declare(SqlProvisioningMode.Apply, DatabaseRole.Owner, "other").BuildAsync());
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await Declare(SqlProvisioningMode.Verify, DatabaseRole.Owner).BuildAsync());

        // Assert: the role is still the first one.
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03202");
        failure.Message.ShouldBe("SQL engine 'verify' cannot verify database 'sales'. The declared principal 'app' is not stored as it is declared. "
            + "Verify mode does not store it. Declare the database in Apply mode first.");
        await using var verified = await Declare(SqlProvisioningMode.Verify, DatabaseRole.Reader).BuildAsync();
        verified.State.ShouldBe(EngineState.Running);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Verify requires the stored password of a declared principal and does not replace it")]
    public async Task BuildAsync_ChangedPassword_ShouldBeRefusedInVerifyMode()
    {
        // Arrange
        SqlDatabaseEngineBuilder Declare(SqlProvisioningMode mode, string password) => CreateBuilder("verify")
            .AddDatabase("sales", database =>
            {
                database.Provisioning = mode;
                database.AddPrincipal("app", DatabaseRole.Owner, principal => principal.FromPassword(password));
            });
        await using (await Declare(SqlProvisioningMode.Apply, "the first password").BuildAsync())
        {
        }

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await Declare(SqlProvisioningMode.Verify, "another password").BuildAsync());

        // Assert: the first password is still the stored one.
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03202");
        failure.Message.ShouldBe("SQL engine 'verify' cannot verify database 'sales'. The declared principal 'app' is not stored as it is declared. "
            + "Verify mode does not store it. Declare the database in Apply mode first.");
        await using var verified = await Declare(SqlProvisioningMode.Verify, "the first password").BuildAsync();
        verified.State.ShouldBe(EngineState.Running);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: a failed provisioning disposes the engine and leaves no worker thread running")]
    public async Task BuildAsync_ProvisioningFails_ShouldDisposeTheEngineAndJoinItsWorkers()
    {
        // Arrange: an existing database created with another collation than the one declared.
        await using (var seeding = SqlDatabaseEngine.Create("seed", new SqlDatabaseEngineOptions { RootPath = _rootPath }))
        {
            await seeding.CreateDatabaseAsync("sales", Collation.CaseInsensitive);
        }

        RecordingWorker? worker = null;
        RecordingServer? server = null;
        SqlDatabaseEngine? product = null;
        var builder = CreateBuilder("fails");
        builder.AddWorker(engine => worker = new RecordingWorker(product = engine));

        // The server factory runs after every worker is attached, so the worker has pumped a pass on
        // its own thread before provisioning starts.
        builder.AddServer(engine =>
        {
            worker!.Started.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            return server = new RecordingServer(engine);
        });
        builder.AddDatabase("sales", database => database.Script("orders", createOrders));

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync());

        // Assert: the refusal is coded, and the engine, its server and its worker were released
        // before the build threw, the worker's pump thread joined.
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03102");
        failure.Message.ShouldStartWith(
            "CS03102: SQL engine 'fails', database 'sales': the database was created with default collation 'case_insensitive', but it is declared with 'binary'.",
            Case.Sensitive);
        product.ShouldNotBeNull().State.ShouldBe(EngineState.Disposed);
        server.ShouldNotBeNull().Stops.ShouldBe(1);
        worker.ShouldNotBeNull().Disposals.ShouldBe(1);
        worker.PumpThread.ShouldNotBeNull().IsAlive.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: a database declared with the collation it has is accepted")]
    public async Task BuildAsync_DeclaredCollationMatches_ShouldOpenTheDatabase()
    {
        // Arrange
        await using (var seeding = SqlDatabaseEngine.Create("seed", new SqlDatabaseEngineOptions { RootPath = _rootPath }))
        {
            await seeding.CreateDatabaseAsync("people", Collation.CaseInsensitive);
        }

        // Act
        await using var engine = await CreateBuilder("collated")
            .AddDatabase("people", database => database.DefaultCollation = Collation.CaseInsensitive)
            .AddDatabase("fresh", database => database.DefaultCollation = Collation.CaseInsensitive)
            .BuildAsync();

        // Assert: an existing database keeps its collation, and a new one is born on the declared one.
        engine.TryGetDatabase("people", out SqlDatabase? people).ShouldBeTrue();
        people!.Catalog.DefaultCollation.ShouldBeSameAs(Collation.CaseInsensitive);
        engine.TryGetDatabase("fresh", out SqlDatabase? fresh).ShouldBeTrue();
        fresh!.Catalog.DefaultCollation.ShouldBeSameAs(Collation.CaseInsensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: the engine refuses to drop a declared database, and drops any other")]
    public async Task DropDatabaseAsync_DeclaredDatabase_ShouldBeRefused()
    {
        // Arrange
        await using var engine = await SqlDatabaseEngine.CreateBuilder("owner")
            .AddDatabase("sales", database => database.Script("orders", createOrders)).BuildAsync();
        await engine.CreateDatabaseAsync("adhoc");

        // Act
        var refusal = await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await engine.DropDatabaseAsync("SALES"));
        await engine.DropDatabaseAsync("adhoc");

        // Assert: the declaration owns the database (owner decision 56), the refusal names it as
        // declared and says how to drop it, and the database stays open.
        refusal.ObjectName.ShouldBe("sales");
        refusal.OwningSchema.ShouldBe("sales");
        refusal.Operation.ShouldBe("DROP DATABASE");
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK03003");
        refusal.Message.ShouldBe(
            "SQL engine 'owner' declares database 'sales' (SqlDatabaseEngineBuilder.AddDatabase), so DROP DATABASE is " +
            "refused. Remove the declaration from the engine builder and rebuild the engine before dropping it.");
        engine.TryGetDatabase("sales", out SqlDatabase? _).ShouldBeTrue();
        engine.TryGetDatabase("adhoc", out SqlDatabase? _).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: a database declared again from its own callback is refused")]
    public void AddDatabase_ReenteredFromItsCallback_ShouldRefuseTheDuplicate()
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("reentrant");

        // Act
        var duplicate = Should.Throw<InvalidOperationException>(() =>
            builder.AddDatabase("sales", _ => builder.AddDatabase("SALES")));
        builder.AddDatabase("sales");

        // Assert: the inner declaration met the outer one, and the failed outer one was withdrawn.
        duplicate.Message.ShouldBe("SQL engine 'reentrant' already declares database 'sales'.");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: a change to the server options after Build does not reach the server")]
    public async Task ServerOptions_ChangedAfterBuild_ShouldNotReachTheServer()
    {
        // Arrange
        SqlDatabaseServerOptions? captured = null;
        var builder = SqlDatabaseEngine.CreateBuilder("served-options");
        builder.AddServer(server =>
        {
            server.Listener = new InMemoryConnectionListener();
            server.MaxSessions = 8;
            captured = server;
        });
        var direct = new SqlDatabaseServerOptions { Listener = new InMemoryConnectionListener(), MaxSessions = 3 };

        // Act
        await using var engine = await builder.BuildAsync();
        await using var other = SqlDatabaseEngine.Create("direct", new SqlDatabaseEngineOptions());
        var created = SqlDatabaseServer.Create(other, direct);
        captured!.MaxSessions = 0;
        direct.MaxSessions = 0;

        // Assert: each server keeps its own checked copy.
        var server = engine.Servers.ShouldHaveSingleItem().ShouldBeOfType<SqlDatabaseServer>();
        server.ServerOptions.ShouldNotBeSameAs(captured);
        server.ServerOptions.MaxSessions.ShouldBe(8);
        created.ServerOptions.ShouldNotBeSameAs(direct);
        created.ServerOptions.MaxSessions.ShouldBe(3);
        await created.DisposeAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: a change to the options after Build, or after Create, does not reach the engine")]
    public async Task Options_ChangedAfterBuild_ShouldNotReachTheEngine()
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("snapshot");
        builder.Options.PageWriteBackBatchSize = 64;
        builder.Options.MaintenanceInterval = TimeSpan.FromMinutes(7);
        var options = new SqlDatabaseEngineOptions { PageWriteBackBatchSize = 64 };

        // Act
        await using var built = await builder.BuildAsync();
        await using var created = SqlDatabaseEngine.Create("created", options);
        builder.Options.PageWriteBackBatchSize = 1;
        builder.Options.MaintenanceInterval = TimeSpan.FromSeconds(1);
        options.PageWriteBackBatchSize = 1;

        // Assert: each engine keeps its own copy (the write-back worker reads the batch size on
        // every pass, so the caller's object used to reach a running engine).
        built.EngineOptions.ShouldNotBeSameAs(builder.Options);
        built.EngineOptions.PageWriteBackBatchSize.ShouldBe(64);
        built.EngineOptions.MaintenanceInterval.ShouldBe(TimeSpan.FromMinutes(7));
        created.EngineOptions.ShouldNotBeSameAs(options);
        created.EngineOptions.PageWriteBackBatchSize.ShouldBe(64);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: the options copy keeps every option")]
    public async Task Options_Snapshot_ShouldCopyEveryOption()
    {
        // Arrange: every option away from its default. The strategy is the one the engine uses, so
        // the root path is set beside it only to show the copy keeps it.
        var clock = new Assimalign.Cohesion.Database.Tests.ManualTimeProvider();
        var strategy = new TestObjects.CrashCaptureSqlStorageStrategy();
        string rootPath = Path.Combine(_rootPath, "unused-root");
        var options = new SqlDatabaseEngineOptions
        {
            RootPath = rootPath,
            StorageStrategy = strategy,
            Durability = Assimalign.Cohesion.Database.Storage.StorageCommitDurability.None,
            GroupCommitWindow = TimeSpan.FromMilliseconds(7),
            StatementTimeout = TimeSpan.FromSeconds(11),
            LockTimeout = TimeSpan.FromMilliseconds(222),
            StatementMemoryBudget = 3 * 1024 * 1024,
            TempDirectory = Path.Combine(rootPath, ".spill"),
            TempSpaceQuota = 7 * 1024 * 1024,
            StatementTempSpaceQuota = 5 * 1024 * 1024,
            CheckpointInterval = TimeSpan.FromMinutes(9),
            CheckpointJournalSize = 3 * 1024 * 1024,
            WorkerFailureWindow = TimeSpan.FromSeconds(42),
            WorkerFailureMinimumPasses = 5,
            JournalSizeLimit = 12 * 1024 * 1024,
            BufferPoolCapacity = 2 * 1024 * 1024,
            PageWriteBackInterval = TimeSpan.FromSeconds(3),
            PageWriteBackBatchSize = 33,
            MaintenanceInterval = TimeSpan.FromMinutes(4),
            DeferredUndoRetryDelay = TimeSpan.FromMilliseconds(250),
            UndoLedgerLimit = 512 * 1024,
            UndoMemoryLimit = 48 * 1024,
            TimeProvider = clock,
            ExpressionNestingLimit = 99,
        };

        // Act
        await using var engine = SqlDatabaseEngine.Create("every-option", options);
        var copy = engine.EngineOptions;

        // Assert
        engine.Name.ShouldBe("every-option");
        copy.Durability.ShouldBe(options.Durability);
        copy.GroupCommitWindow.ShouldBe(options.GroupCommitWindow);
        copy.StatementTimeout.ShouldBe(options.StatementTimeout);
        copy.LockTimeout.ShouldBe(options.LockTimeout);
        copy.StatementMemoryBudget.ShouldBe(options.StatementMemoryBudget);
        copy.TempDirectory.ShouldBe(options.TempDirectory);
        copy.TempSpaceQuota.ShouldBe(options.TempSpaceQuota);
        copy.StatementTempSpaceQuota.ShouldBe(options.StatementTempSpaceQuota);
        copy.CheckpointInterval.ShouldBe(options.CheckpointInterval);
        copy.CheckpointJournalSize.ShouldBe(options.CheckpointJournalSize);
        copy.WorkerFailureWindow.ShouldBe(options.WorkerFailureWindow);
        copy.WorkerFailureMinimumPasses.ShouldBe(options.WorkerFailureMinimumPasses);
        copy.JournalSizeLimit.ShouldBe(options.JournalSizeLimit);
        copy.BufferPoolCapacity.ShouldBe(options.BufferPoolCapacity);
        copy.PageWriteBackInterval.ShouldBe(options.PageWriteBackInterval);
        copy.PageWriteBackBatchSize.ShouldBe(options.PageWriteBackBatchSize);
        copy.MaintenanceInterval.ShouldBe(options.MaintenanceInterval);
        copy.DeferredUndoRetryDelay.ShouldBe(options.DeferredUndoRetryDelay);
        copy.UndoLedgerLimit.ShouldBe(options.UndoLedgerLimit);
        copy.UndoMemoryLimit.ShouldBe(options.UndoMemoryLimit);
        copy.TimeProvider.ShouldBeSameAs(clock);
        copy.ExpressionNestingLimit.ShouldBe(options.ExpressionNestingLimit);
        copy.RootPath.ShouldNotBeNull();
        copy.RootPath.ShouldBe(options.RootPath);
        copy.StorageStrategy.ShouldBeSameAs(strategy);

        // Every property, the internal ones included: an option added to either set fails here
        // until Snapshot copies it and this test checks it.
        typeof(SqlDatabaseEngineOptions).GetProperties().Length.ShouldBe(19);
        typeof(SqlDatabaseEngineOptions)
            .GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            .Length.ShouldBe(24);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: a name that breaks the database-name rule is refused at the declaration")]
    [InlineData("..")]
    [InlineData("../escaped")]
    [InlineData("nested/escaped")]
    [InlineData("nested\\escaped")]
    [InlineData("a:b")]
    [InlineData("CON")]
    [InlineData("nul.db")]
    [InlineData("sales.")]
    [InlineData("sal\u00E9s")]
    public async Task AddDatabase_NameBreakingTheRule_ShouldBeRefusedAtTheCall(string name)
    {
        // Arrange
        var builder = CreateBuilder("names");
        int configured = 0;

        // Act
        var refusal = Should.Throw<ArgumentException>(() => builder.AddDatabase(name, _ => configured++));
        await using var engine = await builder.BuildAsync(TestTimeout.Token());

        // Assert: refused before its callback ran and before anything exists, so the build that
        // follows declares nothing and nothing is written outside the root.
        refusal.ParamName.ShouldBe("name");
        refusal.Message.ShouldStartWith("A database name must be 1 to 128 ASCII letters, digits, underscores, hyphens and dots,", Case.Sensitive);
        configured.ShouldBe(0);
        engine.DeclaredDatabases.ShouldBeEmpty();
        Directory.Exists(Path.Combine(Path.GetDirectoryName(_rootPath)!, "escaped")).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: the engine refuses a database name that reaches outside its root path")]
    public async Task DatabaseCores_NameOutsideTheRoot_ShouldBeRefused()
    {
        // Arrange: a directory beside the engine's root, which a "../victim" drop used to delete
        // (the strategy combined the name with the root path as given, and the drop does not
        // check that the database exists first).
        string root = Path.Combine(_rootPath, "root");
        string victim = Path.Combine(_rootPath, "victim");
        Directory.CreateDirectory(victim);
        await using var engine = SqlDatabaseEngine.Create("escape", new SqlDatabaseEngineOptions { RootPath = root });

        // Act
        var create = await Should.ThrowAsync<ArgumentException>(async () => await engine.CreateDatabaseAsync("../escaped"));
        var collated = await Should.ThrowAsync<ArgumentException>(async () => await engine.CreateDatabaseAsync("../escaped", Collation.Binary));
        var open = await Should.ThrowAsync<ArgumentException>(async () => await engine.OpenDatabaseAsync(".."));
        var drop = await Should.ThrowAsync<ArgumentException>(async () => await engine.DropDatabaseAsync("../victim"));

        // Assert: nothing outside the root was created, opened or deleted.
        create.ParamName.ShouldBe("name");
        collated.ParamName.ShouldBe("name");
        open.ParamName.ShouldBe("name");
        drop.ParamName.ShouldBe("name");
        drop.Message.ShouldStartWith("A database name must be 1 to 128 ASCII letters, digits, underscores, hyphens and dots,", Case.Sensitive);
        Directory.Exists(Path.Combine(_rootPath, "escaped")).ShouldBeFalse();
        Directory.Exists(victim).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: a database is declared once per engine, and a reusable schema must name it")]
    public void AddDatabase_Declarations_ShouldBeCheckedAtTheCall()
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("declarations");
        int configured = 0;
        builder.AddDatabase("sales", _ => configured++);

        // Act
        var duplicate = Should.Throw<InvalidOperationException>(() => builder.AddDatabase("SALES", _ => configured++));
        var mismatch = Should.Throw<ArgumentException>(() => builder.AddDatabase("reports", database => database.Schema(_sales)));
        var twice = Should.Throw<InvalidOperationException>(() => builder.AddDatabase("ledger", database =>
        {
            database.Schema(schema => schema.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
            }));
            database.Schema(schema => schema.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
            }));
        }));
        var mode = Should.Throw<ArgumentOutOfRangeException>(() => builder.AddDatabase("audit", database => database.Provisioning = (SqlProvisioningMode)7));

        // Assert: refused before its callback ran, case-insensitively, as database names compare.
        configured.ShouldBe(1);
        duplicate.Message.ShouldBe("SQL engine 'declarations' already declares database 'sales'.");
        mismatch.ParamName.ShouldBe("schema");
        twice.Message.ShouldBe("Schema 'dbo' has already been declared.");
        mode.ParamName.ShouldBe("value");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: the declarations are frozen once the build began")]
    public async Task SqlDatabaseBuilder_AfterBuild_ShouldRefuseChanges()
    {
        // Arrange
        SqlDatabaseBuilder? declared = null;
        var builder = SqlDatabaseEngine.CreateBuilder("frozen").AddDatabase("sales", database => declared = database);
        await using var engine = await builder.BuildAsync();

        // Act / Assert
        Should.Throw<InvalidOperationException>(() => declared!.DefaultCollation = Collation.Binary);
        Should.Throw<InvalidOperationException>(() => declared!.Provisioning = SqlProvisioningMode.Verify);
        Should.Throw<InvalidOperationException>(() => declared!.Schema(_sales));
        Should.Throw<InvalidOperationException>(() => builder.AddDatabase("late"));
        await Should.ThrowAsync<InvalidOperationException>(async () => await builder.BuildAsync());
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: a canceled build creates nothing")]
    public async Task BuildAsync_Canceled_ShouldCreateNothing()
    {
        // Arrange
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        SqlDatabaseEngine? product = null;
        var builder = CreateBuilder("canceled").AddDatabase("sales", database => database.Script("orders", createOrders));
        builder.AddWorker(engine => new RecordingWorker(product = engine));

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () => await builder.BuildAsync(canceled.Token));

        // Assert
        product.ShouldBeNull();
        Directory.Exists(_rootPath).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning: AddServer with options creates a SQL server over the engine, and disposes the listener of one it cannot create")]
    public async Task AddServer_WithOptions_ShouldCreateTheModelsServer()
    {
        // Arrange
        var listener = new InMemoryConnectionListener();
        var builder = SqlDatabaseEngine.CreateBuilder("served");
        builder.AddServer(server => server.Listener = listener);
        var refused = SqlDatabaseEngine.CreateBuilder("unserved");
        SqlDatabaseEngine? product = null;
        refused.AddWorker(engine => new RecordingWorker(product = engine));
        refused.AddServer(server => server.MaxSessions = 4);

        // Act
        await using var engine = await builder.BuildAsync();
        var failure = await Should.ThrowAsync<ArgumentException>(async () => await refused.BuildAsync());

        // Assert
        var server = engine.Servers.ShouldHaveSingleItem().ShouldBeOfType<SqlDatabaseServer>();
        server.Engine.ShouldBeSameAs(engine);
        failure.ShouldNotBeNull();
        product.ShouldNotBeNull().State.ShouldBe(EngineState.Disposed);
    }

    private const string createOrders = "CREATE TABLE orders (Id BIGINT NOT NULL, Item TEXT, CONSTRAINT PK_orders PRIMARY KEY (Id))";

    private static readonly SqlSchema _sales = SqlSchema.Create("sales", db => db.Schema(schema =>
        schema.Table("orders", table =>
        {
            table.Column("Id").BigintType().NotNull();
            table.Constraint("PK_orders").PrimaryKey("Id");
            table.Column("Item").TextType();
        })));

    private SqlDatabaseEngineBuilder CreateBuilder(string name)
    {
        var builder = SqlDatabaseEngine.CreateBuilder(name);
        builder.Options.RootPath = _rootPath;
        return builder;
    }

    private static async Task<long> CountAsync(SqlDatabaseSession session, string table)
    {
        await using var result = (await session.ExecuteAsync($"SELECT COUNT(*) FROM {table}"))
            .ShouldBeAssignableTo<DatabaseResultSet>()!;
        await foreach (var row in result.GetRowsAsync())
        {
            return row.GetValue(0).ShouldBeOfType<long>();
        }

        throw new InvalidOperationException("COUNT(*) returned no row.");
    }
}
