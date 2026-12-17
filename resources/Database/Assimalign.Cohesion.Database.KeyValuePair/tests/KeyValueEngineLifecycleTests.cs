using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.KeyValuePair.Catalog;
using Assimalign.Cohesion.Database.KeyValuePair.Storage;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

using static KeyValueTestHarness;

/// <summary>
/// The engine as a data machine: operational from creation with its worker
/// inventory pumping, database lifecycle (create/open/drop), durable disposal,
/// and restart recovery over both file sets (data + catalog) — entries AND the
/// primary key index must survive a reopen.
/// </summary>
public sealed class KeyValueEngineLifecycleTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), "cohesion-kv-tests", Guid.NewGuid().ToString("N"));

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

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Engine: Create returns an operational data machine with the five-worker inventory")]
    public void Create_NewEngine_ShouldBeOperationalWithWorkerInventory()
    {
        // Arrange / Act
        using var engine = KeyValueDatabaseEngine.Create("kv-inventory", new KeyValueDatabaseEngineOptions());

        // Assert
        engine.State.ShouldBe(EngineState.Running);
        engine.Model.ShouldBe(EngineModel.KeyValuePair);
        engine.Workers.Count.ShouldBe(5);
        engine.Workers.Select(worker => worker.Kind).ShouldBe(
        [
            DatabaseEngineWorkerKind.WriteAheadFlush,
            DatabaseEngineWorkerKind.PageWriteBack,
            DatabaseEngineWorkerKind.Checkpoint,
            DatabaseEngineWorkerKind.VersionPurge,
            DatabaseEngineWorkerKind.IndexMaintenance,
        ]);
        engine.Workers.ShouldAllBe(worker => worker.Name.StartsWith("kv-inventory/"));
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Engine: Databases create, enumerate, and drop")]
    public async Task DatabaseLifecycle_CreateEnumerateDrop_ShouldRoundTrip()
    {
        // Arrange
        await using var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions());

        // Act
        var database = await engine.CreateDatabaseAsync("kv", TestTimeout.Token());
        database.ShouldBeOfType<KeyValueDatabase>();

        var names = new List<string>();
        await foreach (var found in engine.GetDatabasesAsync(TestTimeout.Token()))
        {
            names.Add(found.Name);
        }

        // The typed overload binds an out-var lookup; an explicitly typed base out still binds the base's.
        bool typedFound = engine.TryGetDatabase("kv", out var typed);
        KeyValueDatabase? lookedUp = typed;
        bool baseFound = engine.TryGetDatabase("kv", out DatabaseInstance? untyped);

        await engine.DropDatabaseAsync("kv", TestTimeout.Token());

        // Assert
        names.ShouldBe(["kv"]);
        typedFound.ShouldBeTrue();
        lookedUp.ShouldBeSameAs(database);
        baseFound.ShouldBeTrue();
        untyped.ShouldBeSameAs(database);
        engine.TryGetDatabase("kv", out _).ShouldBeFalse();
        await Should.ThrowAsync<DatabaseNotFoundException>(async () => await engine.OpenDatabaseAsync("kv", TestTimeout.Token()));
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Engine: Disposal is idempotent and terminal")]
    public async Task Dispose_Twice_ShouldBeIdempotentAndTerminal()
    {
        // Arrange
        var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions());
        await engine.CreateDatabaseAsync("kv", TestTimeout.Token());

        // Act
        await engine.DisposeAsync();
        await engine.DisposeAsync();

        // Assert
        engine.State.ShouldBe(EngineState.Disposed);
        Should.Throw<ObjectDisposedException>(() => engine.TryGetDatabase("kv", out _));
    }

    /// <summary>
    /// The root engine base's guards (concrete-types plan §6.4, the engine's guards): every member
    /// checks the name, then disposal, then the token, and the enumeration checks disposal when it
    /// is called. Before the base, the engine checked disposal first, did not check the name in
    /// <c>TryGetDatabase</c>, and checked disposal at the enumeration's first <c>MoveNextAsync</c>.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Engine: the base checks the name, then disposal, then the token, and the enumeration at its call")]
    public async Task Members_InvalidNameDisposedOrCanceled_ShouldCheckNameThenDisposalThenToken()
    {
        // Arrange
        var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions());
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var canceledOpen = await Should.ThrowAsync<OperationCanceledException>(async () => await engine.OpenDatabaseAsync("kv", canceled.Token));
        var unnamedLookup = Should.Throw<ArgumentException>(() => engine.TryGetDatabase(default, out _));
        await engine.DisposeAsync();

        // Act
        var unnamedCreate = await Should.ThrowAsync<ArgumentException>(async () => await engine.CreateDatabaseAsync(default, canceled.Token));
        var disposedCreate = await Should.ThrowAsync<ObjectDisposedException>(async () => await engine.CreateDatabaseAsync("kv", canceled.Token));
        var disposedEnumeration = Should.Throw<ObjectDisposedException>(() => engine.GetDatabasesAsync());

        // Assert
        canceledOpen.ShouldNotBeNull();
        unnamedLookup.Message.ShouldStartWith("A database name is required.", Case.Sensitive);
        unnamedCreate.ParamName.ShouldBe("name");
        disposedCreate.ShouldNotBeNull();
        disposedEnumeration.ShouldNotBeNull();
    }

    /// <summary>
    /// Databases that fail to close are one component of the engine's disposal aggregate
    /// (concrete-types plan §6.4): one failure is reported as itself, and two or more inside one
    /// nested aggregate, "One or more key-value databases failed to close.". Before the root base,
    /// the engine's single aggregate held each database's failure directly.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Engine: databases that fail to close are one component of the engine's aggregate, several of them nested")]
    public async Task DisposeAsync_DatabasesFailToClose_ShouldReportThemAsOneComponent()
    {
        // Arrange: quiet workers, and a database of each engine holding a durable write; every
        // journal flush of the closes fails.
        var single = await CreateWithWritesAsync("single", databases: 1);
        var several = await CreateWithWritesAsync("several", databases: 2);

        // Act
        AggregateException singleFailure;
        AggregateException severalFailure;
        using (FaultInjectingJournalStorageStrategy.FailJournalFlushes(100))
        {
            singleFailure = await Should.ThrowAsync<AggregateException>(async () => await single.DisposeAsync());
            severalFailure = await Should.ThrowAsync<AggregateException>(async () => await several.DisposeAsync());
        }

        // Assert
        singleFailure.Message.ShouldStartWith("One or more components of engine 'single' failed to close.", Case.Sensitive);
        singleFailure.InnerExceptions.ShouldHaveSingleItem().ShouldBeOfType<StorageOfflineException>();
        severalFailure.Message.ShouldStartWith("One or more components of engine 'several' failed to close.", Case.Sensitive);
        var databases = severalFailure.InnerExceptions.ShouldHaveSingleItem().ShouldBeOfType<AggregateException>();
        databases.Message.ShouldStartWith("One or more key-value databases failed to close.", Case.Sensitive);
        databases.InnerExceptions.Count.ShouldBe(2);
        databases.InnerExceptions.ShouldAllBe(failure => failure is StorageOfflineException);
        single.State.ShouldBe(EngineState.Disposed);
        several.State.ShouldBe(EngineState.Disposed);

        static async Task<KeyValueDatabaseEngine> CreateWithWritesAsync(string name, int databases)
        {
            var engine = KeyValueDatabaseEngine.Create(name, new KeyValueDatabaseEngineOptions
            {
                StorageStrategy = new FaultInjectingJournalStorageStrategy(durable: true),
                CheckpointInterval = TimeSpan.FromHours(1),
                PageWriteBackInterval = TimeSpan.FromHours(1),
                MaintenanceInterval = TimeSpan.FromHours(1),
            });

            for (int index = 0; index < databases; index++)
            {
                var database = await engine.CreateDatabaseAsync($"{name}-{index}", TestTimeout.Token());
                await using var session = await database.CreateSessionAsync();
                await database.PutAsync(session, Bytes("key"), Bytes("value"), cancellationToken: TestTimeout.Token());
            }

            return engine;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Recovery: Committed entries and the primary index survive a restart over both file sets")]
    public async Task Restart_CommittedEntries_ShouldRecoverDataAndIndex()
    {
        // Arrange: a file-backed engine — the restart reopens the REAL file sets
        // (data + catalog), so this proves journal recovery, catalog reload, and
        // primary-index re-attachment together.
        var putETags = new Dictionary<string, long>();

        await using (var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath }))
        {
            var database = await engine.CreateDatabaseAsync("kv", TestTimeout.Token());
            await using var session = await database.CreateSessionAsync();

            foreach (string key in new[] { "alpha", "bravo", "charlie" })
            {
                var put = await database.PutAsync(session, Bytes(key), Bytes("v-" + key), cancellationToken: TestTimeout.Token());
                putETags[key] = put.ETag!.Value;
            }

            await database.TryDeleteAsync(session, Bytes("bravo"), cancellationToken: TestTimeout.Token());
        }

        // Act: a fresh engine over the same root.
        await using (var reopened = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath }))
        {
            var database = await reopened.OpenDatabaseAsync("kv", TestTimeout.Token());
            await using var session = await database.CreateSessionAsync();

            // Assert: point reads ride the recovered primary index (a get IS an
            // index seek — a broken re-attachment cannot pass this).
            var alpha = await database.GetAsync(session, Bytes("alpha"), TestTimeout.Token());
            Text(alpha!.Value.Value).ShouldBe("v-alpha");
            alpha.Value.ETag.ShouldBe(putETags["alpha"]);

            (await database.GetAsync(session, Bytes("bravo"), TestTimeout.Token())).ShouldBeNull();

            var keys = new List<string>();
            await foreach (var entry in database.ScanAsync(session, null, TestTimeout.Token()))
            {
                keys.Add(Text(entry.Key));
            }

            keys.ShouldBe(["alpha", "charlie"]);

            // And the recovered database accepts new writes.
            (await database.PutAsync(session, Bytes("delta"), Bytes("post-restart"), cancellationToken: TestTimeout.Token()))
                .Applied.ShouldBeTrue();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Recovery: A transaction never committed is scrubbed from data and index on reopen")]
    public async Task Restart_UncommittedTransaction_ShouldScrubUnprovenWriter()
    {
        // Arrange: an explicit transaction writes but never commits; the engine
        // disposes underneath it (the abort path) — and, decisively, the reopen
        // must classify + scrub whatever reached the journal.
        await using (var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath }))
        {
            var database = await engine.CreateDatabaseAsync("kv", TestTimeout.Token());
            await using var session = await database.CreateSessionAsync();
            await database.PutAsync(session, Bytes("committed"), Bytes("stays"), cancellationToken: TestTimeout.Token());

            await session.BeginTransactionAsync(TestTimeout.Token());
            await database.PutAsync(session, Bytes("uncommitted"), Bytes("goes"), cancellationToken: TestTimeout.Token());
            // No commit: engine disposal aborts the in-flight transaction.
        }

        // Act
        await using (var reopened = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath }))
        {
            var database = await reopened.OpenDatabaseAsync("kv", TestTimeout.Token());
            await using var session = await database.CreateSessionAsync();

            // Assert
            (await database.GetAsync(session, Bytes("uncommitted"), TestTimeout.Token())).ShouldBeNull();
            (await database.ExistsAsync(session, Bytes("uncommitted"), TestTimeout.Token())).ShouldBeFalse();
            Text((await database.GetAsync(session, Bytes("committed"), TestTimeout.Token()))!.Value.Value).ShouldBe("stays");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Format: A database on a newer entry-space format is rejected at open")]
    public async Task Open_NewerEntrySpaceFormat_ShouldBeRejected()
    {
        // Arrange: create a database, then forge its catalog's format marker to a
        // future version (the compatibility gate is the catalog marker).
        await using (var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath }))
        {
            var database = await engine.CreateDatabaseAsync("kv", TestTimeout.Token());
            await database.Catalog.SetEntrySpaceFormatVersionAsync(99, TestTimeout.Token());
        }

        // Act / Assert
        await using (var reopened = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath }))
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await reopened.OpenDatabaseAsync("kv", TestTimeout.Token()));

            failure.Message.ShouldContain("uses entry-space format 99, but this engine supports only format 5", Case.Sensitive);
            failure.Message.ShouldContain("newer engine");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Format: A new database is stamped with entry-space format 5 and reopens (#1194)")]
    public async Task Create_ShouldStampCurrentEntrySpaceFormat()
    {
        // Arrange / Act
        await using (var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath }))
        {
            var database = await engine.CreateDatabaseAsync("kv", TestTimeout.Token());
            var catalog = database.Catalog;
            catalog.EntrySpaceFormatVersion.ShouldBe(5);
            catalog.GetIndexRegistrations().ShouldHaveSingleItem();
            await using var session = await database.CreateSessionAsync();
            await database.PutAsync(session, Bytes("alpha"), Bytes("one"), cancellationToken: TestTimeout.Token());
        }

        // Assert
        await using var reopened = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath });
        var reopenedDatabase = await reopened.OpenDatabaseAsync("kv", TestTimeout.Token());
        reopenedDatabase.Catalog.EntrySpaceFormatVersion.ShouldBe(5);
        await using var reader = await reopenedDatabase.CreateSessionAsync();
        Text((await reopenedDatabase.GetAsync(reader, Bytes("alpha"), TestTimeout.Token()))!.Value.Value).ShouldBe("one");
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Format: Earlier entry-space formats are refused at open, their files untouched (#1808)")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Open_OlderEntrySpaceFormat_ShouldBeRefusedWithoutTouchingFiles(int older)
    {
        // An older marker must refuse even a tree with a compatible page format.
        await using (var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath }))
        {
            var database = await engine.CreateDatabaseAsync("kv", TestTimeout.Token());
            await using var session = await database.CreateSessionAsync();
            await database.PutAsync(session, Bytes("alpha"), Bytes("one"), cancellationToken: TestTimeout.Token());
            await database.Catalog.SetEntrySpaceFormatVersionAsync(older, TestTimeout.Token());
        }

        var before = Directory.GetFiles(_rootPath, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);

        // Act
        await using var reopened = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath });
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await reopened.OpenDatabaseAsync("kv", TestTimeout.Token()));

        // Assert: the refusal names the database, both formats and the remedy, and the
        // gate read only the catalog: nothing was written.
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV06107");
        failure.Message.ShouldStartWith($"Database 'kv' uses entry-space format {older}, but this engine supports only format 5.", Case.Sensitive);
        failure.Message.ShouldContain("#1152");
        reopened.TryGetDatabase("kv", out _).ShouldBeFalse();
        await reopened.DisposeAsync();

        foreach (var (path, bytes) in before)
        {
            File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes).ShouldBeTrue($"{path} was modified by the refused open");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Only an absent or current marker permits primary index bootstrap")]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Open_CatalogWithoutRegistration_ShouldCheckMarkerBeforeBootstrap(int? marker)
    {
        // Arrange: both initial file sets exist, but no primary index was registered.
        // Deleting the catalog of a finished database instead models a lost catalog or drop.
        string directory = Path.Combine(_rootPath, "kv");
        Directory.CreateDirectory(directory);
        foreach (string set in new[] { "keyvalue", "catalog" })
        {
            using var initial = KeyValueStorage.Create(
                StorageStream.FromFile(Path.Combine(directory, set + ".dat"), FileMode.CreateNew, FileShare.Read),
                StorageStream.FromFile(Path.Combine(directory, set + ".log"), FileMode.CreateNew, FileShare.Read),
                StorageStream.FromFile(Path.Combine(directory, set + ".bak"), FileMode.CreateNew, FileShare.Read),
                set == "catalog" ? "kv/catalog" : "kv");
            if (set == "catalog" && marker.HasValue)
            {
                await KeyValueCatalog.Open(initial).SetEntrySpaceFormatVersionAsync(marker.Value, TestTimeout.Token());
            }
        }

        // Act
        await using var reopened = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath });
        if (marker is 1 or 4)
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await reopened.OpenDatabaseAsync("kv", TestTimeout.Token()));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV06107");
            failure.Message.ShouldContain($"uses entry-space format {marker},");
            return;
        }
        var database = await reopened.OpenDatabaseAsync("kv", TestTimeout.Token());

        // Assert: the primary index was bootstrapped and the current marker stamped.
        var catalog = database.Catalog;
        catalog.EntrySpaceFormatVersion.ShouldBe(5);
        catalog.GetIndexRegistrations().ShouldHaveSingleItem();
        await using var session = await database.CreateSessionAsync();
        await database.PutAsync(session, Bytes("alpha"), Bytes("one"), cancellationToken: TestTimeout.Token());
        Text((await database.GetAsync(session, Bytes("alpha"), TestTimeout.Token()))!.Value.Value).ShouldBe("one");
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: A missing catalog is refused before opening data (#1238)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_MissingCatalog_ShouldRefuseWithoutChangingFiles(bool populated)
    {
        // Arrange
        await using (var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath }))
        {
            var database = await engine.CreateDatabaseAsync("kv", TestTimeout.Token());
            await using var session = await database.CreateSessionAsync();
            if (populated)
            {
                await database.PutAsync(session, Bytes("alpha"), Bytes("one"), cancellationToken: TestTimeout.Token());
            }
        }
        foreach (string path in Directory.GetFiles(Path.Combine(_rootPath, "kv"), "catalog.*")) { File.Delete(path); }
        var before = Directory.GetFiles(_rootPath, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);

        // Act: even an unavailable data file must not be opened before the missing-catalog check.
        await using var reopened = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath });
        DatabaseException failure;
        using (var held = File.Open(Path.Combine(_rootPath, "kv", "keyvalue.dat"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            failure = await Should.ThrowAsync<DatabaseException>(async () => await reopened.OpenDatabaseAsync("kv", TestTimeout.Token()));
        }
        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV06106");
        failure.Message.ShouldContain("data set", Case.Sensitive);
        failure.Message.ShouldContain("catalog", Case.Sensitive);
        failure.Message.ShouldContain("restore the complete database from backup", Case.Sensitive);
        reopened.TryGetDatabase("kv", out _).ShouldBeFalse();
        await reopened.DisposeAsync();
        Directory.GetFiles(_rootPath, "*", SearchOption.AllDirectories).ShouldBe(before.Keys, ignoreOrder: true);
        foreach (var (path, bytes) in before) { File.ReadAllBytes(path).ShouldBe(bytes, $"{path} was modified by the refused open"); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: Catalog format gates run before opening data (#1238, #1270)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_RefusedCatalog_ShouldValidateBeforeOpeningData(bool storageFormat)
    {
        // Arrange
        await using (var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath }))
        {
            var database = await engine.CreateDatabaseAsync("kv", TestTimeout.Token());
            if (!storageFormat) { await database.Catalog.SetEntrySpaceFormatVersionAsync(1, TestTimeout.Token()); }
        }
        if (storageFormat) { StorageFormatFiles.WriteVersion(Path.Combine(_rootPath, "kv", "catalog.dat"), version: 2); }
        string dataPath = Path.Combine(_rootPath, "kv", "keyvalue.dat");
        byte[] before = File.ReadAllBytes(dataPath);

        // Act
        await using var reopened = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath });
        DatabaseException failure;
        using (var held = File.Open(dataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            failure = await Should.ThrowAsync<DatabaseException>(async () => await reopened.OpenDatabaseAsync("kv", TestTimeout.Token()));
        }

        // Assert
        failure.Message.ShouldContain(storageFormat ? "catalog file set" : "entry-space format 1", Case.Sensitive);
        reopened.TryGetDatabase("kv", out _).ShouldBeFalse();
        File.ReadAllBytes(dataPath).ShouldBe(before);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Format: A database whose primary index is in B-tree page format 1 is refused at open with CK06101, its files untouched (#1194)")]
    public async Task Open_PrimaryIndexInFormatOne_ShouldBeRefused()
    {
        // Arrange: a closed database whose index pages are rewritten into the layout
        // engines before #1194 wrote (entries ordered by key alone, no page stamp).
        await using (var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath }))
        {
            var database = await engine.CreateDatabaseAsync("kv", TestTimeout.Token());
            await using var session = await database.CreateSessionAsync();
            await database.PutAsync(session, Bytes("alpha"), Bytes("one"), cancellationToken: TestTimeout.Token());
        }

        LegacyBTreePages.DowngradeDataFiles(_rootPath).ShouldBeGreaterThan(0);
        var before = Directory.GetFiles(_rootPath, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);

        // Act
        await using var reopened = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath });
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await reopened.OpenDatabaseAsync("kv", TestTimeout.Token()));

        // Assert: the coded refusal names the database and both formats, and the open
        // wrote nothing — it failed before recovery's scrub and checkpoint.
        failure.Message.ShouldStartWith("Database 'kv' cannot be opened. " + IndexFormatException.ErrorCode + ": ", Case.Sensitive);
        failure.Message.ShouldContain("uses B-tree page format 1, but this engine supports only format 3", Case.Sensitive);
        failure.InnerException.ShouldBeOfType<IndexFormatException>().FoundVersion.ShouldBe(1);

        foreach (var (path, bytes) in before)
        {
            File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes).ShouldBeTrue($"{path} was modified by the refused open");
        }
    }

    /// <summary>
    /// The storage refuses a file set in another storage format with <c>CK06001</c> (#1251).
    /// A database has a data and a catalog file set, so the engine names the database and the
    /// one that was refused.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Format: a file set in storage format 4 is refused at open with CK06001 naming the database and the file set, its files untouched (#1251, #1253)")]
    [InlineData("data")]
    [InlineData("catalog")]
    public async Task Open_FileSetInPreviousStorageFormat_ShouldBeRefusedNamingTheDatabaseAndTheFileSet(string role)
    {
        // Arrange: a closed database whose page 0 in one file set names storage format 4.
        await using (var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath }))
        {
            var database = await engine.CreateDatabaseAsync("kv", TestTimeout.Token());
            await using var session = await database.CreateSessionAsync();
            await database.PutAsync(session, Bytes("alpha"), Bytes("one"), cancellationToken: TestTimeout.Token());
        }

        bool catalog = role == "catalog";
        string storageName = catalog ? "kv/catalog" : "kv";
        StorageFormatFiles.WriteVersion(Path.Combine(_rootPath, "kv", catalog ? "catalog.dat" : "keyvalue.dat"), version: 4);
        var before = Directory.GetFiles(_rootPath, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);

        // Act
        await using var reopened = KeyValueDatabaseEngine.Create("keyvalue-engine", new KeyValueDatabaseEngineOptions { RootPath = _rootPath });
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await reopened.OpenDatabaseAsync("kv", TestTimeout.Token()));

        // Assert
        failure.Message.ShouldStartWith(
            $"Database 'kv' cannot be opened: its {role} file set '{storageName}' was refused. {StorageFormatException.ErrorCode}: ",
            Case.Sensitive);
        failure.Message.ShouldContain("uses storage format 4, but this engine supports only storage format 5", Case.Sensitive);
        failure.InnerException.ShouldBeOfType<StorageFormatException>().FoundVersion.ShouldBe(4);
        reopened.TryGetDatabase("kv", out _).ShouldBeFalse();
        Directory.GetFiles(_rootPath, "*", SearchOption.AllDirectories).Length.ShouldBe(before.Count);
        foreach (var (path, bytes) in before)
        {
            File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes).ShouldBeTrue($"{path} was modified by the refused open");
        }
    }
}
