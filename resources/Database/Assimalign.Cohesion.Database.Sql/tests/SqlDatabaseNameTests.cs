using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Database names compare ignoring case. The directory takes the lower-case
/// spelling, and the header preserves the created name. Exact directory checks
/// exercise this mapping on case-sensitive and case-insensitive file systems.
/// </summary>
public sealed class SqlDatabaseNameTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), "cohesion-sql-names", Guid.NewGuid().ToString("N"));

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

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Engine root: the model's data file set is recognized")]
    public void DataFileSet_EngineRootRecognition_ShouldIncludeModelSet()
    {
        // Arrange
        string set = SqlStorageStrategy.DataFileSet;

        // Act
        bool recognized = global::Assimalign.Cohesion.Database.Internal.DatabaseRootDirectory.DataFileSets.Contains(set);

        // Assert
        recognized.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Names: a database created as 'sales' and opened again as 'SALES' is the same database, with its data and its created name (#1392)")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenDatabaseAsync_CaseVariantOfACreatedDatabase_ShouldOpenItWithItsData(bool onDisk)
    {
        // Arrange
        var engine = CreateEngine(onDisk);
        var created = await engine.CreateDatabaseAsync("sales", TestTimeout.Token());
        await WriteAsync(created, 11);
        engine = await CloseAsync(engine, created, onDisk);

        // Act
        var opened = await engine.OpenDatabaseAsync("SALES", TestTimeout.Token());
        var again = await engine.OpenDatabaseAsync("Sales", TestTimeout.Token());

        // Assert: one database, with its row, reporting the spelling it was created with.
        (await ReadAsync(opened)).ShouldBe([11]);
        again.ShouldBeSameAs(opened);
        opened.Name.ToString().ShouldBe("sales");
        AssertDirectories(onDisk, "sales");
        await engine.DisposeAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Names: a declaration of 'SALES' opens the database an earlier build created as 'sales' (#1392)")]
    public async Task BuildAsync_DeclarationInAnotherCase_ShouldOpenTheExistingDatabase()
    {
        // Arrange
        await using (var first = await Declare("sales").BuildAsync(TestTimeout.Token()))
        {
            first.TryGetDatabase("sales", out SqlDatabase? created).ShouldBeTrue();
            await WriteAsync(created!, 11);
        }

        // Act
        await using var second = await Declare("SALES").BuildAsync(TestTimeout.Token());

        // Assert: opened, not created again beside it.
        second.TryGetDatabase("SALES", out SqlDatabase? opened).ShouldBeTrue();
        (await ReadAsync(opened!)).ShouldBe([11]);
        opened!.Name.ToString().ShouldBe("sales");
        AssertDirectories(onDisk: true, "sales");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Open: logical absence retains its precise exception and shared diagnostic")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenDatabaseAsync_AbsentName_ShouldCarryLogicalAbsenceDiagnostic(bool onDisk)
    {
        // Arrange
        await using var engine = CreateEngine(onDisk);
        // Act
        var failure = await Should.ThrowAsync<DatabaseNotFoundException>(async () => await engine.OpenDatabaseAsync("absent", TestTimeout.Token()));
        // Assert
        failure.GetType().ShouldBe(typeof(DatabaseNotFoundException));
        failure.InnerException.ShouldBeNull();
        CheckDiagnostic(failure, "CK03002");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Storage open: missing files retain the physical absence diagnostic")]
    [InlineData(true)]
    [InlineData(false)]
    public void OpenStorage_AbsentFileSet_ShouldCarryPhysicalAbsenceDiagnostic(bool onDisk)
    {
        // Arrange
        Internal.SqlStorageStrategy strategy = onDisk
            ? new Internal.FileSystemSqlStorageStrategy(_rootPath)
            : new Internal.InMemorySqlStorageStrategy();
        // Act
        var failure = Should.Throw<DatabaseException>(() => strategy.OpenStorage("absent"));
        // Assert
        failure.GetType().ShouldBe(typeof(DatabaseException));
        failure.InnerException.ShouldBeNull();
        CheckDiagnostic(failure, "CK06005");
        Directory.Exists(_rootPath).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Names: a create of 'SALES' after 'sales' is refused as existing, open or not (#1392)")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateDatabaseAsync_CaseVariantOfAnExistingDatabase_ShouldBeRefused(bool onDisk)
    {
        // Arrange
        var engine = CreateEngine(onDisk);
        var created = await engine.CreateDatabaseAsync("sales", TestTimeout.Token());
        await WriteAsync(created, 11);

        // Act: refused while it is open, then by its files once it is closed.
        var whileOpen = await Should.ThrowAsync<DatabaseException>(async () => await engine.CreateDatabaseAsync("SALES", TestTimeout.Token()));
        engine = await CloseAsync(engine, created, onDisk);
        var whileClosed = await Should.ThrowAsync<DatabaseException>(async () => await engine.CreateDatabaseAsync("Sales", TestTimeout.Token()));

        // Assert: the refusals left the database as it was.
        whileOpen.ShouldNotBeOfType<DatabaseNotFoundException>();
        whileClosed.ShouldNotBeOfType<DatabaseNotFoundException>();
        CheckDiagnostic(whileOpen, "CK03001");
        CheckDiagnostic(whileClosed, "CK03001");
        AssertDirectories(onDisk, "sales");
        (await ReadAsync(await engine.OpenDatabaseAsync("sales", TestTimeout.Token()))).ShouldBe([11]);
        await engine.DisposeAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Create: a closed declared database is established and its files are preserved")]
    public async Task CreateDatabaseAsync_ClosedDeclaredDatabase_ShouldRefuseWithoutChangingFilesAsync()
    {
        // Arrange
        var token = TestTimeout.Token();
        await using var engine = await Declare("sales").BuildAsync(token);
        var created = await engine.OpenDatabaseAsync("sales", token);
        await created.DisposeAsync();
        engine.TryGetDatabase("sales", out _).ShouldBeFalse();
        var before = FormatProbeCrash.Snapshot(_rootPath);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await engine.CreateDatabaseAsync("sales", token));

        // Assert
        CheckDiagnostic(failure, "CK03001");
        engine.TryGetDatabase("sales", out _).ShouldBeFalse();
        FormatProbeCrash.AssertUnchanged(_rootPath, before);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Names: a drop of 'SALES' drops the database created as 'sales' (#1392)")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DropDatabaseAsync_CaseVariantOfACreatedDatabase_ShouldDropIt(bool onDisk)
    {
        // Arrange
        var engine = CreateEngine(onDisk);
        var created = await engine.CreateDatabaseAsync("sales", TestTimeout.Token());
        await WriteAsync(created, 11);
        engine = await CloseAsync(engine, created, onDisk);

        // Act
        await engine.DropDatabaseAsync("SALES", TestTimeout.Token());

        // Assert: the files are gone, so the name opens nothing and creates afresh.
        AssertDirectories(onDisk);
        await Should.ThrowAsync<DatabaseNotFoundException>(async () => await engine.OpenDatabaseAsync("sales", TestTimeout.Token()));
        var recreated = await engine.CreateDatabaseAsync("Sales", TestTimeout.Token());
        recreated.Name.ToString().ShouldBe("Sales");
        await engine.DisposeAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Enumeration recovers both databases and omits a dropped database after restart")]
    public async Task GetDatabasesAsync_AfterRestart_ShouldRecoverOnlyRemainingDatabases()
    {
        // Arrange
        var token = TestTimeout.Token();
        await using (var first = CreateEngine(onDisk: true))
        {
            await WriteAsync(await first.CreateDatabaseAsync("Zulu", token), 22);
            await WriteAsync(await first.CreateDatabaseAsync("alpha", token), 11);
        }

        // Act and assert
        await using (var restarted = CreateEngine(onDisk: true))
        {
            var databases = await restarted.GetDatabasesAsync(token).ToArrayAsync(token);
            databases.Select(database => database.Name.ToString()).ShouldBe(["alpha", "Zulu"]);
            (await ReadAsync(databases[0])).ShouldBe([11]);
            (await ReadAsync(databases[1])).ShouldBe([22]);
            await restarted.DropDatabaseAsync("alpha", token);
        }

        await using var remaining = CreateEngine(onDisk: true);
        var survivor = (await remaining.GetDatabasesAsync(token).ToArrayAsync(token)).ShouldHaveSingleItem();
        survivor.Name.ToString().ShouldBe("Zulu");
        (await ReadAsync(survivor)).ShouldBe([22]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Enumeration reopens a database its holder closed in memory")]
    public async Task GetDatabasesAsync_ClosedInMemory_ShouldReopenWithData()
    {
        // Arrange
        var token = TestTimeout.Token();
        await using var engine = CreateEngine(onDisk: false);
        var created = await engine.CreateDatabaseAsync("Sales", token);
        await WriteAsync(created, 11);
        await created.DisposeAsync();
        engine.OpenDatabases.ShouldBeEmpty();
        engine.TryGetDatabase("Sales", out _).ShouldBeFalse();

        // Act
        var reopened = (await engine.GetDatabasesAsync(token).ToArrayAsync(token)).ShouldHaveSingleItem();

        // Assert
        reopened.ShouldNotBeSameAs(created);
        reopened.Name.ToString().ShouldBe("Sales");
        engine.OpenDatabases.ShouldHaveSingleItem().ShouldBeSameAs(reopened);
        (await ReadAsync(reopened)).ShouldBe([11]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Listing requires the data file set in a valid storage location")]
    public async Task GetDatabaseNames_WithoutDataFileSet_ShouldOmitName()
    {
        // Arrange
        var token = TestTimeout.Token();
        var strategy = new FileSystemSqlStorageStrategy(_rootPath);
        await using var engine = SqlDatabaseEngine.Create("names", new() { StorageStrategy = strategy });
        await engine.CreateDatabaseAsync("valid", token);
        string orphan = Directory.CreateDirectory(Path.Combine(_rootPath, "orphan")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(orphan, "sql.log"), [], token);
        string stray = Directory.CreateDirectory(Path.Combine(_rootPath, "Stray")).FullName;
        await File.WriteAllBytesAsync(DatabaseFileNames.GetFiles(stray, SqlStorageStrategy.DataFileSet).Data, [], token);

        // Act
        var names = strategy.GetDatabaseNames().Select(name => name.ToString()).ToArray();
        var databases = await engine.GetDatabasesAsync(token).ToArrayAsync(token);

        // Assert
        names.ShouldBe(["valid"]);
        databases.ShouldHaveSingleItem().Name.ToString().ShouldBe("valid");
        engine.FailedOpens.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Enumeration skips a name dropped after listing and continues without a failed open")]
    public async Task GetDatabasesAsync_NameDroppedAfterListing_ShouldSkipItAndContinue()
    {
        // Arrange
        var token = TestTimeout.Token();
        var strategy = new FaultInjectingJournalSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("names", new() { StorageStrategy = strategy });
        await engine.CreateDatabaseAsync("alpha", token);
        var middle = await engine.CreateDatabaseAsync("middle", token);
        var last = await engine.CreateDatabaseAsync("zulu", token);
        await middle.DisposeAsync();
        await last.DisposeAsync();

        // Act after the engine has captured the strategy's names but before it opens the second.
        await using var databases = engine.GetDatabasesAsync(token).GetAsyncEnumerator();
        (await databases.MoveNextAsync()).ShouldBeTrue();
        databases.Current.Name.ToString().ShouldBe("alpha");
        strategy.DropStorage("middle");

        // Assert
        (await databases.MoveNextAsync()).ShouldBeTrue();
        databases.Current.Name.ToString().ShouldBe("zulu");
        (await databases.MoveNextAsync()).ShouldBeFalse();
        engine.FailedOpens.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Enumeration propagates a refused file set and records the failed open")]
    public async Task GetDatabasesAsync_RefusedFileSet_ShouldThrowAndRecordFailure()
    {
        // Arrange
        var token = TestTimeout.Token();
        await using (var first = CreateEngine(onDisk: true))
        {
            await first.CreateDatabaseAsync("legacy", token);
        }
        StorageFormatFiles.WriteVersion(Path.Combine(_rootPath, "legacy", "sql.dat"), version: 4);
        await using var engine = CreateEngine(onDisk: true);
        await using var databases = engine.GetDatabasesAsync(token).GetAsyncEnumerator();

        // Act
        var refusal = await Should.ThrowAsync<DatabaseException>(async () => await databases.MoveNextAsync());

        // Assert
        refusal.InnerException.ShouldBeOfType<StorageFormatException>().FoundVersion.ShouldBe(4);
        var failure = engine.FailedOpens.ShouldHaveSingleItem();
        failure.Name.ToString().ShouldBe("legacy");
        failure.ExceptionType.ShouldBe(nameof(SqlDataStorageFormatException));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Names: opens under two spellings list one database, by the name it was created with (#1392)")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetDatabasesAsync_AfterCaseVariantOpens_ShouldReportOneDatabase(bool onDisk)
    {
        // Arrange: created with mixed case, then opened as two other spellings.
        var engine = CreateEngine(onDisk);
        var created = await engine.CreateDatabaseAsync("Sales", TestTimeout.Token());
        engine = await CloseAsync(engine, created, onDisk);
        await engine.OpenDatabaseAsync("SALES", TestTimeout.Token());
        await engine.OpenDatabaseAsync("sales", TestTimeout.Token());

        // Act
        var names = new List<string>();
        await foreach (var database in engine.GetDatabasesAsync(TestTimeout.Token()))
        {
            names.Add(database.Name.ToString());
        }

        // Assert
        names.ShouldBe(["Sales"]);
        AssertDirectories(onDisk, "sales");
        await engine.DisposeAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Names: a database's directory is the lower case of its name and holds the three database files, as a case-sensitive file system sees them (#1392)")]
    public async Task CreateDatabaseAsync_UpperCaseName_ShouldCreateTheLowerCaseDirectory()
    {
        // Arrange
        await using var engine = CreateEngine(onDisk: true);

        // Act
        await engine.CreateDatabaseAsync("SALES", TestTimeout.Token());

        // Assert: the exact entries on disk, compared ordinally.
        AssertDirectories(onDisk: true, "sales");
        Directory.EnumerateFiles(Path.Combine(_rootPath, "sales")).Select(Path.GetFileName).Order(StringComparer.Ordinal)
            .ShouldBe(["sql.bak", "sql.dat", "sql.log"]);
        Directory.EnumerateFiles(_rootPath).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Names: a dotted name keeps its own files beside its prefix (#1392)")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateDatabaseAsync_DottedNameBesideItsPrefix_ShouldKeepTheirFilesApart(bool onDisk)
    {
        // Arrange
        var engine = CreateEngine(onDisk);
        var sales = await engine.CreateDatabaseAsync("sales", TestTimeout.Token());
        await WriteAsync(sales, 11);

        // Act
        var lookalike = await engine.CreateDatabaseAsync("sales.audit", TestTimeout.Token());
        await WriteAsync(lookalike, 22);
        await sales.DisposeAsync();
        engine = await CloseAsync(engine, lookalike, onDisk);

        // Assert: both reopen with their own rows, and a drop of one leaves the other.
        AssertDirectories(onDisk, "sales", "sales.audit");
        (await ReadAsync(await engine.OpenDatabaseAsync("sales", TestTimeout.Token()))).ShouldBe([11]);
        (await ReadAsync(await engine.OpenDatabaseAsync("sales.audit", TestTimeout.Token()))).ShouldBe([22]);
        await engine.DropDatabaseAsync("sales", TestTimeout.Token());
        AssertDirectories(onDisk, "sales.audit");
        (await ReadAsync(await engine.OpenDatabaseAsync("SALES.AUDIT", TestTimeout.Token()))).ShouldBe([22]);
        await engine.DisposeAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Names: a directory without a data file is no database: an open does not find it, a create refuses it, a drop clears it (#1392)")]
    public async Task OpenDatabaseAsync_DirectoryWithoutADataFile_ShouldNotFindIt()
    {
        // Arrange: an interrupted drop can leave only the journal.
        await using var engine = CreateEngine(onDisk: true);
        string directory = Path.Combine(_rootPath, "sales");
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Combine(directory, "sql.log"), [], TestTimeout.Token());

        // Act
        var open = await Should.ThrowAsync<DatabaseNotFoundException>(async () => await engine.OpenDatabaseAsync("SALES", TestTimeout.Token()));
        var create = await Should.ThrowAsync<DatabaseException>(async () => await engine.CreateDatabaseAsync("sales", TestTimeout.Token()));
        var afterCreate = Directory.EnumerateFiles(directory).Select(Path.GetFileName).ToArray();
        await engine.DropDatabaseAsync("Sales", TestTimeout.Token());
        var afterDrop = Directory.EnumerateDirectories(_rootPath).ToArray();
        var created = await engine.CreateDatabaseAsync("Sales", TestTimeout.Token());

        // Assert: the journal survives both refusals and is cleared by the drop.
        CheckDiagnostic(open, "CS03401");
        open.Message.ShouldBe("Creation of database 'SALES' did not finish. Declare it on the engine builder with AddDatabase " +
            "so the engine finishes creation at startup, or call DropDatabaseAsync and then CreateDatabaseAsync to start again.");
        create.ShouldNotBeOfType<DatabaseNotFoundException>();
        CheckDiagnostic(create, "CS03401");
        create.Message.ShouldBe("Creation of database 'sales' did not finish. Declare it on the engine builder with AddDatabase " +
            "so the engine finishes creation at startup, or call DropDatabaseAsync and then CreateDatabaseAsync to start again.");
        afterCreate.ShouldBe(["sql.log"]);
        afterDrop.ShouldBeEmpty();
        created.Name.ToString().ShouldBe("Sales");
        AssertDirectories(onDisk: true, "sales");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Names: a lookup of a name that breaks the rule finds nothing instead of throwing (#1392)")]
    [InlineData("CON")]
    [InlineData("a:b")]
    [InlineData("salés")]
    [InlineData("../victim")]
    public async Task TryGetDatabase_NameThatBreaksTheRule_ShouldFindNothing(string name)
    {
        // Arrange
        await using var engine = CreateEngine(onDisk: false);

        // Act
        bool found = engine.TryGetDatabase(name, out var database);

        // Assert: no such database is ever open, so the lookup is a miss, not a refusal.
        found.ShouldBeFalse();
        database.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Partial drop: every subset of removed files refuses unchanged storage (#1158)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_PartialDrop_ShouldNeverReopen(bool populated)
    {
        // Arrange: remove each nonempty subset of the database files.
        string[] names = ["sql.dat", "sql.log", "sql.bak"];
        int refused = 0;
        for (int removed = 1; removed < (1 << names.Length); removed++)
        {
            string name = "drop" + removed;
            await using (var first = CreateEngine(onDisk: true))
            {
                var database = await first.CreateDatabaseAsync(name, TestTimeout.Token());
                if (populated) { await WriteAsync(database, 1); }
            }
            string directory = Path.Combine(_rootPath, name);
            for (int index = 0; index < names.Length; index++)
            {
                if ((removed & (1 << index)) != 0) { File.Delete(Path.Combine(directory, names[index])); }
            }
            var before = Directory.GetFiles(directory).ToDictionary(path => Path.GetFileName(path)!, File.ReadAllBytes);
            await using var engine = CreateEngine(onDisk: true);

            // Act
            await Should.ThrowAsync<DatabaseException>(() => engine.OpenDatabaseAsync(name, TestTimeout.Token()).AsTask());

            // Assert
            Directory.GetFiles(directory).Select(Path.GetFileName).Order().ShouldBe(before.Keys.Order());
            foreach (var file in before) { File.ReadAllBytes(Path.Combine(directory, file.Key!)).ShouldBe(file.Value); }
            refused++;
        }
        refused.ShouldBe(7);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Names: refused create open and drop preserve a sibling directory and every database file (#1219)")]
    [InlineData("../victim")]
    [InlineData("..\\victim")]
    [InlineData("rooted")]
    [InlineData("..")]
    [InlineData("a:b")]
    [InlineData("CON")]
    [InlineData("COM1")]
    [InlineData("LPT9")]
    public async Task DatabaseOperations_OutsideRootName_ShouldRefuseWithoutTouchingDisk(string input)
    {
        // Arrange: the canary is a sibling of the engine's data root, all inside this test's directory.
        string root = Path.Combine(_rootPath, "data");
        string victim = Path.Combine(_rootPath, "victim");
        Directory.CreateDirectory(victim);
        string canary = Path.Combine(victim, "keep.txt");
        File.WriteAllText(canary, "keep");
        string name = input == "rooted" ? victim : input;
        await using var engine = SqlDatabaseEngine.Create("containment", new SqlDatabaseEngineOptions { RootPath = root });
        var valid = await engine.CreateDatabaseAsync("valid", TestTimeout.Token());
        await valid.DisposeAsync();
        var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);

        // Act
        await Should.ThrowAsync<ArgumentException>(async () => await engine.CreateDatabaseAsync(name, TestTimeout.Token()));
        await Should.ThrowAsync<ArgumentException>(async () => await engine.OpenDatabaseAsync(name, TestTimeout.Token()));
        await Should.ThrowAsync<ArgumentException>(async () => await engine.DropDatabaseAsync(name, TestTimeout.Token()));

        // Assert: invalid names reach no filesystem operation, including recursive deletion.
        File.ReadAllText(canary).ShouldBe("keep");
        Directory.GetDirectories(root).Select(Path.GetFileName).ShouldBe(["valid"]);
        Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order().ShouldBe(before.Keys.Order());
        foreach (var file in before) { File.ReadAllBytes(file.Key).ShouldBe(file.Value); }
        (await engine.OpenDatabaseAsync("valid", TestTimeout.Token())).Name.ToString().ShouldBe("valid");
    }

    private SqlDatabaseEngine CreateEngine(bool onDisk)
        => SqlDatabaseEngine.Create("names", onDisk ? new SqlDatabaseEngineOptions { RootPath = _rootPath } : new SqlDatabaseEngineOptions());

    private SqlDatabaseEngineBuilder Declare(string database)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("names");
        builder.Options.RootPath = _rootPath;
        return builder.AddDatabase(database);
    }

    // Closes a database so the next open reads its files: on disk, the engine restarts over the
    // same root; in memory, the holder disposes the database and the engine keeps its files.
    private async Task<SqlDatabaseEngine> CloseAsync(SqlDatabaseEngine engine, SqlDatabase database, bool onDisk)
    {
        if (!onDisk)
        {
            await database.DisposeAsync();
            return engine;
        }

        await engine.DisposeAsync();
        return CreateEngine(onDisk);
    }

    // The directories under the root, exactly: what a case-sensitive file system would see.
    private void AssertDirectories(bool onDisk, params string[] expected)
    {
        if (!onDisk)
        {
            return;
        }

        Directory.EnumerateDirectories(_rootPath).Select(Path.GetFileName).Order(StringComparer.Ordinal).ShouldBe(expected);
    }

    private static async Task WriteAsync(SqlDatabase database, int id)
    {
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await session.ExecuteAsync("CREATE TABLE notes (id INT NOT NULL)", cancellationToken: TestTimeout.Token());
        await session.ExecuteAsync($"INSERT INTO notes (id) VALUES ({id})", cancellationToken: TestTimeout.Token());
    }

    private static async Task<int[]> ReadAsync(SqlDatabase database)
    {
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        var set = (await session.ExecuteAsync("SELECT id FROM notes", cancellationToken: TestTimeout.Token()))
            .ShouldBeAssignableTo<DatabaseResultSet>().ShouldNotBeNull();
        var ids = new List<int>();
        await using (set)
        {
            await foreach (var row in set.GetRowsAsync())
            {
                ids.Add(Convert.ToInt32(row.GetValue(0)));
            }
        }

        return [.. ids];
    }
    private static void CheckDiagnostic(DatabaseException failure, string code)
    {
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.Message.ShouldBe(failure.Message);
        diagnostic.Severity.ShouldBe(Assimalign.Cohesion.Database.Types.DiagnosticSeverity.Error);
        diagnostic.Start.ShouldBeNull();
        diagnostic.End.ShouldBeNull();
        failure.Message.StartsWith(code + ": ", StringComparison.Ordinal).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - The orphan directory message gives the full storage path (#2275)")]
    public void CreateStorage_RootWithDotSegment_ShouldReportResolvedDirectory()
    {
        // Arrange
        var strategy = new FileSystemSqlStorageStrategy(Path.Combine(_rootPath, "."));
        string directory = Directory.CreateDirectory(Path.Combine(_rootPath, "sales")).FullName;

        // Act
        var failure = Should.Throw<DatabaseException>(() => strategy.CreateStorage("sales"));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK06004");
        failure.Message.ShouldBe($"Database 'sales' has a directory without a database in it at '{directory}'. " +
            "Call DropDatabaseAsync, then CreateDatabaseAsync.");
    }
}
