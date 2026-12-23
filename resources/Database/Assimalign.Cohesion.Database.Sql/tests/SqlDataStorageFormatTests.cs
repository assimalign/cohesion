using System.Threading;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

/// <summary>
/// SQL format 51 requires a single catalog marker. Refused opens preserve both
/// clean and unclean files. Each index tree carries an independent page version.
/// </summary>
public sealed class SqlDataStorageFormatTests : IDisposable
{
    private const string testDatabase = "format-db";

    private static readonly DateTimeOffset _instant = new(2026, 9, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), "cohesion-sql-format", Guid.NewGuid().ToString("N"));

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
                // Best-effort cleanup
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Data-storage format: a new database is created on format 51 and reopens (#1099, #1194, #1241, E3)")]
    public async Task Create_NewDatabase_ShouldUseCurrentFormatAndReopen()
    {
        // Arrange + Act: create, write temporal keys, close.
        await CreateDatabaseAsync(formatVersion: null);

        // Assert: force sorting to keep this format test on the temporal identity seek.
        // Default primary-key ordering is independently covered by the ordered-access tests.
        await using var engine = CreateEngine();
        var database = await engine.OpenDatabaseAsync(testDatabase);
        database.Catalog.RecordSpaceFormatVersion.ShouldBe(51);
        SqlRowCodec.RecordSpaceFormatVersion.ShouldBe(51);

        await using var session = await database.CreateSessionAsync();
        (await IdsAsync(session, "SELECT id FROM events WHERE at = @p ORDER BY id+0", _instant.ToOffset(TimeSpan.FromHours(9)))).ShouldBe([1, 2]);
        session.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("seek:ix_at");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Data-storage format: an older database is refused at open and its files are left untouched (#1099, #1194, #1241, E3)")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(27)]
    [InlineData(28)]
    [InlineData(29)]
    [InlineData(30)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(34)]
    [InlineData(35)]
    [InlineData(36)]
    [InlineData(37)]
    [InlineData(38)]
    [InlineData(39)]
    [InlineData(40)]
    [InlineData(41)]
    [InlineData(42)]
    [InlineData(43)]
    [InlineData(44)]
    [InlineData(45)]
    [InlineData(46)]
    [InlineData(47)]
    [InlineData(48)]
    [InlineData(49)]
    [InlineData(50)]
    public async Task Open_OlderFormat_ShouldBeRefusedWithoutTouchingFiles(int version)
    {
        await CreateDatabaseAsync(formatVersion: version);
        var before = Snapshot();

        // Act
        await using var engine = CreateEngine();
        var refusal = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync(testDatabase));

        // Assert: the message names the database, both formats and the remedy —
        // drop and create again, since create refuses a name whose storage
        // exists.
        refusal.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS06041");
        engine.FailedOpens.ShouldHaveSingleItem().FailureCode.ShouldBe("CS06041");
        engine.FailedOpens[0].ExceptionType.ShouldBe(refusal.GetType().Name);
        refusal.Message.ShouldContain($"Database '{testDatabase}' uses data-storage format {version}");
        refusal.Message.ShouldContain("this engine supports only format 51");
        refusal.Message.ShouldContain("drop the database (DropDatabaseAsync) and create it again");
        refusal.Message.ShouldContain("export its data with the engine that wrote it");
        refusal.Message.ShouldContain("#1152");

        // ...no file was written, so nothing was upgraded or stamped: the next
        // open is refused the same way.
        AssertUnchanged(before);
        (await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync(testDatabase)))
            .Message.ShouldBe(refusal.Message);
        AssertUnchanged(before);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Refused catalog: a torn journal tail is preserved by the read-only format probe (#1158)")]
    public async Task Open_OlderCatalogWithTornJournalTail_ShouldRefuseWithoutTruncatingFiles()
    {
        // Arrange
        await CreateDatabaseAsync(formatVersion: 7);
        using (var journal = new FileStream(Path.Combine(_rootPath, testDatabase, "sql.log"), FileMode.Append, FileAccess.Write))
        {
            journal.Write([1, 2, 3]);
        }
        var before = Snapshot();
        await using var engine = CreateEngine();

        // Act
        var refusal = await Should.ThrowAsync<SqlDataStorageFormatException>(() => engine.OpenDatabaseAsync(testDatabase, CancellationToken.None).AsTask());

        // Assert
        refusal.Message.ShouldContain("uses data-storage format 7", Case.Sensitive);
        AssertUnchanged(before);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Data-storage format: a pre-generation counter reaches the format gate and leaves files untouched (B2)")]
    public async Task Open_FormatSevenCounterWithoutGeneration_ShouldUseExistingFormatGate()
    {
        // Arrange: format 7's actual counter tuple, not only its format marker.
        await CreateDatabaseAsync(formatVersion: 7);
        RemoveCounterGeneration();
        var before = Snapshot();

        // Act
        await using var engine = CreateEngine();
        var refusal = await Should.ThrowAsync<SqlDataStorageFormatException>(async () => await engine.OpenDatabaseAsync(testDatabase));

        // Assert: this is the refusal the server forwards as Unavailable.
        refusal.Message.ShouldContain($"Database '{testDatabase}' uses data-storage format 7, but this engine supports only format 51");
        refusal.Message.ShouldContain("export its data with the engine that wrote it");
        refusal.Message.ShouldContain("#1152");
        engine.TryGetDatabase(testDatabase, out _).ShouldBeFalse();
        AssertUnchanged(before);
        (await Should.ThrowAsync<SqlDataStorageFormatException>(async () => await engine.OpenDatabaseAsync(testDatabase)))
            .Message.ShouldBe(refusal.Message);
        AssertUnchanged(before);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - An existing database requires its format marker")]
    public async Task Open_MissingMarker_ShouldRefuseWithoutTouchingFiles()
    {
        await CreateDatabaseAsync(formatVersion: null);
        using (var storage = OpenRawStorage())
        {
            using var iterator = SqlTestCatalog.Scan(storage);
            while (iterator.MoveNext())
            {
                var unit = iterator.Current;
                if (unit.Kind != 8) { continue; }
                using var transaction = storage.BeginTransaction();
                SqlTestCatalog.Delete(storage, transaction, unit.PageId, unit.SlotIndex);
                transaction.Commit();
                break;
            }
        }
        var before = Snapshot();

        await using var engine = CreateEngine();
        var refusal = await Should.ThrowAsync<SqlDataStorageFormatException>(async () => await engine.OpenDatabaseAsync(testDatabase));

        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03401");
        refusal.Message.ShouldContain("inconsistent creation metadata", Case.Sensitive);
        AssertUnchanged(before);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Data-storage format: a current-format counter missing its generation remains catalog damage (B2)")]
    public async Task Open_CurrentFormatCounterWithoutGeneration_ShouldPreserveCatalogRefusal()
    {
        // Arrange: the current marker promises a generation that the counter lacks.
        await CreateDatabaseAsync(formatVersion: null);
        RemoveCounterGeneration();
        var before = Snapshot();

        // Act
        await using var engine = CreateEngine();
        var refusal = await Should.ThrowAsync<DatabaseCorruptionException>(async () => await engine.OpenDatabaseAsync(testDatabase));

        // Assert: catalog corruption is not reported as another engine's format.
        refusal.Message.ShouldContain("Malformed catalog counter record");
        refusal.Code.ShouldBe("CK06003");
        refusal.PageId.ShouldNotBeNull();
        var corruption = StorageCorruptionException.Find(refusal).ShouldNotBeNull();
        corruption.PageId.ShouldBe(refusal.PageId);
        corruption.SlotIndex.ShouldNotBeNull();
        corruption.InnerException.ShouldBeOfType<SqlCatalogException>();
        engine.TryGetDatabase(testDatabase, out _).ShouldBeFalse();
        AssertUnchanged(before);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Data-storage format: a newer database reaches the format gate even with unknown record kinds")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_NewerFormat_ShouldBeRefusedWithoutTouchingFiles(bool unknownRecord)
    {
        // Arrange
        await CreateDatabaseAsync(formatVersion: SqlRowCodec.RecordSpaceFormatVersion + 1);
        if (unknownRecord)
        {
            using var storage = OpenRawStorage();
            using var transaction = storage.BeginTransaction();
            SqlTestCatalog.Insert(storage, transaction, new DatabaseKeyWriter().AppendInt32(999).AppendInt32(1).ToArray());
            transaction.Commit();
        }
        var before = Snapshot();

        // Act
        await using var engine = CreateEngine();
        var refusal = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync(testDatabase));

        // Assert
        refusal.Message.ShouldContain($"Database '{testDatabase}' uses data-storage format {SqlRowCodec.RecordSpaceFormatVersion + 1}");
        refusal.Message.ShouldContain("this engine supports only format 51");
        refusal.Message.ShouldContain("written by a newer engine");
        AssertUnchanged(before);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - CREATE DATABASE: every accepted crash image contains dbo")]
    public async Task CreateDatabaseAsync_EveryCrashPoint_ShouldPublishDboBeforeCurrentFormat()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var creator = SqlDatabaseEngine.Create("creation-crashes", new() { StorageStrategy = storage });
        using var recording = storage.RecordCrashPoints();

        // Act
        await creator.CreateDatabaseAsync(testDatabase, CancellationToken.None);
        recording.Dispose();

        // Assert: exercise real directories through create, open and application Build.
        int preHeader = 0;
        int established = 0;
        var token = TestTimeout.Token();
        for (int point = 0; point < recording.Count; point++)
        {
            var image = recording.Open(point);
            string root = Path.Combine(_rootPath, point.ToString(System.Globalization.CultureInfo.InvariantCulture));
            bool exists = image.StorageExists(testDatabase);
            bool ready = false;
            bool shortPrimary = false;
            bool unwrittenPage = false;
            if (exists)
            {
                string directory = Directory.CreateDirectory(Path.Combine(root, testDatabase)).FullName;
                image.WriteDurableImages(testDatabase, directory);
                var data = image.GetDurableImage(testDatabase).Data;
                shortPrimary = data.Length <= Page.Size;
                unwrittenPage = data.Length == 2 * Page.Size && !data.AsSpan(Page.Size).ContainsAnyExcept((byte)0);
                ready = !shortPrimary && StorageHeaderSlotFormat.TryReadSlot(data, 1, out var slot) && slot.Generation > 1;
                if (shortPrimary) { preHeader++; }
                if (ready) { established++; }
                var before = FormatProbeCrash.Snapshot(root);
                await using var engine = SqlDatabaseEngine.Create("creation-image", new() { RootPath = root });
                var refused = await Should.ThrowAsync<DatabaseException>(async () => await engine.CreateDatabaseAsync(testDatabase, token));
                refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(shortPrimary ? "CS03401" : "CK03001");
                FormatProbeCrash.AssertUnchanged(root, before);
                if (ready)
                {
                    var database = await engine.OpenDatabaseAsync(testDatabase, token);
                    database.Catalog.RecordSpaceFormatVersion.ShouldBe(SqlRowCodec.RecordSpaceFormatVersion);
                    database.Catalog.Namespaces.ShouldHaveSingleItem().Name.ShouldBe("dbo", $"Crash point {point}");
                }
                else
                {
                    var failure = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync(testDatabase, token));
                    failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03401");
                    failure.Message.ShouldContain(unwrittenPage ? "Preserve all files" : "CreateDatabaseAsync", Case.Sensitive);
                    FormatProbeCrash.AssertUnchanged(root, before);
                }
            }

            var builder = Assimalign.Cohesion.Database.Hosting.DatabaseApplication.CreateBuilder();
            builder.AddSqlEngine("creation-build", sql =>
            {
                sql.Options.RootPath = root;
                sql.AddDatabase(testDatabase);
            });
            if (unwrittenPage)
            {
                // Extension can reach disk before the initial data page. The directory
                // has two pages, but page one cannot establish a valid creation prefix.
                var before = FormatProbeCrash.Snapshot(root);
                var failure = Should.Throw<DatabaseException>(() => builder.Build(token));
                failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03401");
                FormatProbeCrash.AssertUnchanged(root, before);
                continue;
            }
            await using var application = builder.Build(token);
            var declared = application.Context.GetEngine("creation-build").ShouldBeOfType<SqlDatabaseEngine>();
            declared.TryGetDatabase(testDatabase, out SqlDatabase? built).ShouldBeTrue();
            built!.Catalog.RecordSpaceFormatVersion.ShouldBe(SqlRowCodec.RecordSpaceFormatVersion);
            built.Catalog.Namespaces.ShouldHaveSingleItem().Name.ShouldBe("dbo", $"Build crash point {point}");
            await using var session = await built.CreateSessionAsync(token);
            (await session.ExecuteAsync("CREATE TABLE t(id INT)", cancellationToken: token)).Status.ShouldBe(DatabaseResultStatus.Success);
            (await session.ExecuteAsync("INSERT INTO t VALUES (1)", cancellationToken: token)).Status.ShouldBe(DatabaseResultStatus.Success);
            (await IdsAsync(session, "SELECT id FROM t", 0)).ShouldBe([1]);
        }
        recording.Count.ShouldBeGreaterThan(1);
        preHeader.ShouldBeGreaterThanOrEqualTo(2);
        established.ShouldBeGreaterThan(0);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Data-storage format: a format-4 database with key-ordered index pages is refused by the gate, its files untouched (#1194)")]
    public async Task Open_FormatFourWithFormatOneIndexPages_ShouldBeRefusedByTheGate()
    {
        // Arrange: a format-4 marker and trees in B-tree page format 1.
        await CreateDatabaseAsync(formatVersion: 4);
        LegacyBTreePages.DowngradeDataFiles(_rootPath).ShouldBeGreaterThan(0);
        var before = Snapshot();

        // Act
        await using var engine = CreateEngine();
        var refusal = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync(testDatabase));

        // Assert: refused on the catalog alone, before any index page is read.
        refusal.Message.ShouldContain($"Database '{testDatabase}' uses data-storage format 4, but this engine supports only format 51", Case.Sensitive);
        refusal.Message.ShouldContain("export its data with the engine that wrote it");
        AssertUnchanged(before);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Data-storage format: index pages in another B-tree page format are refused at open with CK06101 (#1194)")]
    public async Task Open_IndexPagesInFormatOne_ShouldBeRefusedByTheIndexManager()
    {
        // Arrange: the current format-51 marker over index trees in B-tree page format 1 — a
        // marker that does not describe its trees (damage, or a forged marker). The
        // gate passes; the index manager's own check must not.
        await CreateDatabaseAsync(formatVersion: null);
        LegacyBTreePages.DowngradeDataFiles(_rootPath).ShouldBeGreaterThan(0);
        var before = Snapshot();

        // Act
        await using var engine = CreateEngine();
        var refusal = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync(testDatabase));

        // Assert: the coded refusal, carried through the engine's own format error
        // with the index manager's as its cause.
        refusal.ShouldBeOfType<SqlDataStorageFormatException>();
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK06101");
        refusal.Message.ShouldStartWith($"Database '{testDatabase}' uses data-storage format 51, but one of its index trees does not: ", Case.Sensitive);
        refusal.Message.ShouldContain(IndexFormatException.ErrorCode + ": Index '", Case.Sensitive);
        refusal.Message.ShouldContain("uses B-tree page format 1, but this engine supports only format 3", Case.Sensitive);
        var cause = refusal.InnerException.ShouldBeOfType<IndexFormatException>();
        cause.FoundVersion.ShouldBe(1);

        // Nothing was written: the refusal came before recovery's scrub and checkpoint,
        // and a second open is refused the same way.
        AssertUnchanged(before);
        (await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync(testDatabase)))
            .Message.ShouldBe(refusal.Message);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Storage format: refusal names the database and preserves its files")]
    public async Task Open_UnsupportedStorageFormat_ShouldNameDatabaseAndPreserveFiles()
    {
        // Arrange
        await CreateDatabaseAsync(formatVersion: null);
        StorageFormatFiles.WriteVersion(Path.Combine(_rootPath, testDatabase, "sql.dat"), version: 4);
        var before = Snapshot();

        // Act
        await using var engine = CreateEngine();
        var refusal = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync(testDatabase));

        // Assert
        refusal.ShouldBeOfType<SqlDataStorageFormatException>();
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK06001");
        refusal.Message.ShouldStartWith(
            $"Database '{testDatabase}' cannot be opened: its data file was refused. {StorageFormatException.ErrorCode}: ",
            Case.Sensitive);
        refusal.Message.ShouldContain("uses storage format 4, but this engine supports only storage format 5", Case.Sensitive);
        refusal.InnerException.ShouldBeOfType<StorageFormatException>().FoundVersion.ShouldBe(4);
        engine.TryGetDatabase(testDatabase, out _).ShouldBeFalse();
        AssertUnchanged(before);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Data-storage format: a crash image with an unsupported marker retains the entire journal")]
    [InlineData(3)]
    [InlineData(34)]
    [InlineData(35)]
    [InlineData(37)]
    [InlineData(38)]
    [InlineData(39)]
    [InlineData(40)]
    [InlineData(41)]
    [InlineData(42)]
    [InlineData(43)]
    [InlineData(44)]
    [InlineData(45)]
    [InlineData(46)]
    [InlineData(47)]
    [InlineData(48)]
    [InlineData(49)]
    [InlineData(50)]
    public async Task Open_CrashedOlderFormat_ShouldBeRefusedAndStayRecoverable(int version)
    {
        // Arrange: an older-format database (the marker forged before the workload)
        // with committed rows, an uncommitted writer whose records a later commit
        // made durable, then a crash.
        var strategy = new CrashCaptureSqlStorageStrategy();
        var engine = SqlDatabaseEngine.Create("format-crash", new SqlDatabaseEngineOptions { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync(testDatabase);
        var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE events (id INT PRIMARY KEY, at TIMESTAMPTZ)");
        await session.ExecuteAsync("CREATE INDEX ix_at ON events (at)");
        await database.Catalog.SetRecordSpaceFormatVersionAsync(version);
        await session.ExecuteAsync("INSERT INTO events VALUES (1, @a), (2, @b)",
            new Dictionary<string, object?> { ["a"] = _instant, ["b"] = _instant.ToOffset(TimeSpan.FromHours(3)) });
        (await session.BeginTransactionAsync()).ShouldNotBeNull();
        await session.ExecuteAsync("INSERT INTO events VALUES (3, @p)", new Dictionary<string, object?> { ["p"] = _instant });
        var flusher = await database.CreateSessionAsync();
        await flusher.ExecuteAsync("INSERT INTO events VALUES (4, @p)", new Dictionary<string, object?> { ["p"] = _instant.ToOffset(TimeSpan.FromHours(-5)) });

        var crashed = strategy.CaptureDurableImages();
        var dataImage = crashed.GetDurableImage(testDatabase);

        // Act: open twice with an engine that refuses the older format.
        string message;
        await using (var refusingEngine = SqlDatabaseEngine.Create("format-crash-refuse", new SqlDatabaseEngineOptions { StorageStrategy = crashed }))
        {
            message = (await Should.ThrowAsync<DatabaseException>(async () => await refusingEngine.OpenDatabaseAsync(testDatabase))).Message;
            (await Should.ThrowAsync<DatabaseException>(async () => await refusingEngine.OpenDatabaseAsync(testDatabase)))
                .ShouldHaveMessage(message);
        }

        // Assert: the recovered view exposed the marker before any write.
        message.ShouldContain($"Database '{testDatabase}' uses data-storage format {version}");
        AssertSameBytes(crashed.GetDurableImage(testDatabase).Data, dataImage.Data, "data file");
        AssertSameBytes(crashed.GetDurableImage(testDatabase).Journal, dataImage.Journal, "data journal");
        AssertSameBytes(crashed.GetDurableImage(testDatabase).Backup, dataImage.Backup, "data backup");

        // Correct the forged marker using the storage directly. Retain the journal
        // across disposal so the next open can classify the uncommitted writer.
        string directory = Directory.CreateDirectory(Path.Combine(_rootPath, testDatabase)).FullName;
        crashed.WriteDurableImages(testDatabase, directory);
        using (var storage = OpenRawStorage())
        {
            await SqlTestCatalog.Open(storage).SetRecordSpaceFormatVersionAsync(SqlRowCodec.RecordSpaceFormatVersion);
            storage.TakeOffline(StorageOfflineCause.RecoveryInterrupted, "Stop before recovery.", new IOException());
        }

        await using (var recoveringEngine = CreateEngine())
        {
            var recovered = await recoveringEngine.OpenDatabaseAsync(testDatabase);
            await using var verify = await recovered.CreateSessionAsync();
            (await IdsAsync(verify, "SELECT id FROM events WHERE at = @p ORDER BY id+0", _instant)).ShouldBe([1, 2, 4]);
            verify.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("seek:ix_at");
            (await IdsAsync(verify, "SELECT id FROM events WHERE id > @p ORDER BY id", 0)).ShouldBe([1, 2, 4]);
        }

        // The crashed engine's disposal is best-effort (its streams are gated).
        await engine.DisposeAsync();
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Data-storage format: creating over existing storage is refused instead of re-stamping its catalog (#1099)")]
    public async Task Create_OverExistingCatalog_ShouldBeRefusedWithoutStamping()
    {
        // Arrange: a format-3 database, and a strategy that breaks the
        // CreateStorage contract by reopening storage that already exists.
        await CreateDatabaseAsync(formatVersion: 3);
        var before = Snapshot();

        // Act
        await using (var engine = SqlDatabaseEngine.Create("format-reopening", new SqlDatabaseEngineOptions
        {
            StorageStrategy = new ReopeningStorageStrategy(new FileSystemSqlStorageStrategy(_rootPath)),
        }))
        {
            var refusal = await Should.ThrowAsync<DatabaseException>(async () => await engine.CreateDatabaseAsync(testDatabase));

            // Assert: a strategy cannot let creation stamp a populated database.
            refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06041");
            refusal.Message.ShouldBe($"Database '{testDatabase}' cannot be created: its catalog already holds data-storage format 3 and 1 table(s). " +
                "SqlStorageStrategy.CreateStorage must return new, empty storage.");
        }

        // The files are unchanged and a real open still refuses the marker.
        AssertUnchanged(before);
        await using var reopening = CreateEngine();
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await reopening.OpenDatabaseAsync(testDatabase));
        failure.Message.ShouldContain($"Database '{testDatabase}' uses data-storage format 3", Case.Sensitive);
        failure.Message.ShouldContain("this engine supports only format 51", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Data-storage format: a client whose startup names a refused database gets the refusal over the wire (#1099, B2)")]
    [InlineData(3, false)]
    [InlineData(14, false)]
    [InlineData(15, false)]
    [InlineData(16, false)]
    [InlineData(18, false)]
    [InlineData(19, false)]
    [InlineData(20, false)]
    [InlineData(21, false)]
    [InlineData(22, false)]
    [InlineData(32, false)]
    [InlineData(36, false)]
    [InlineData(37, false)]
    [InlineData(45, false)]
    [InlineData(7, true)]
    [InlineData(47, true)]
    [InlineData(48, true)]
    [InlineData(49, true)]
    [InlineData(50, true)]
    public async Task Handshake_OlderFormatDatabase_ShouldSendRefusalToClient(int version, bool removeCounterGeneration)
    {
        // Arrange
        await CreateDatabaseAsync(formatVersion: version);
        if (removeCounterGeneration)
        {
            RemoveCounterGeneration();
        }
        await using var engine = CreateEngine();
        await using var listener = new InMemoryConnectionListener();
        await using var server = SqlDatabaseServer.Create(engine, new SqlDatabaseServerOptions { Listener = listener });
        await server.StartAsync();
        IDuplexConnection connection = await listener.CreateFactory().ConnectAsync(listener.EndPoint, TestTimeout.Token());
        await using var client = new ProtocolTestClient(connection);

        // Act
        await client.SendAsync(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, testDatabase, "tester").Encode());

        // Assert: the engine's actionable refusal, not an opaque internal error,
        // and the session closes.
        var error = ProtocolErrorMessage.Decode((await client.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
        error.Code.ShouldBe(ProtocolErrorCode.Unavailable);
        error.Message.ShouldContain($"Database '{testDatabase}' uses data-storage format {version}, but this engine supports only format 51");
        error.Message.ShouldContain("#1152");
        (await client.ReadAsync()).ShouldBeNull();
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private SqlDatabaseEngine CreateEngine()
        => SqlDatabaseEngine.Create("format", new SqlDatabaseEngineOptions { RootPath = _rootPath });

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Large older catalogs: a refusal preserves every file before real recovery (#1158)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_MultiPageOlderCatalog_ShouldRefuseWithoutWriting(bool storageFormat)
    {
        // Arrange: retain an uncheckpointed catalog that requires physical redo.
        var strategy = new CrashCaptureSqlStorageStrategy();
        Dictionary<string, byte[]> crash;
        await using (var creator = SqlDatabaseEngine.Create("large-catalog", new() { StorageStrategy = strategy }))
        {
            var database = await creator.CreateDatabaseAsync(testDatabase, CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            for (int index = 0; index < 50; index++)
            {
                (await session.ExecuteAsync($"CREATE TABLE t{index} (id INT, name TEXT, value1 INT, value2 INT, value3 INT)", cancellationToken: CancellationToken.None))
                    .Status.ShouldBe(DatabaseResultStatus.Success);
            }
            await database.Catalog.SetRecordSpaceFormatVersionAsync(7, CancellationToken.None);
            var data = strategy.GetDurableImage(testDatabase);
            data.Data.Length.ShouldBeGreaterThan(2 * Page.Size);
            data.Journal.ShouldNotBeEmpty();
            crash = new Dictionary<string, byte[]>
            {
                ["sql.dat"] = data.Data, ["sql.log"] = data.Journal, ["sql.bak"] = data.Backup,
            };
        }
        string directory = Path.Combine(_rootPath, testDatabase);
        Directory.CreateDirectory(directory);
        foreach (var file in crash) { File.WriteAllBytes(Path.Combine(directory, file.Key), file.Value); }
        if (storageFormat) { StorageFormatFiles.WriteVersion(Path.Combine(directory, "sql.dat"), version: 2); }
        var before = Snapshot();
        await using var engine = CreateEngine();

        // Act
        var refusal = await Should.ThrowAsync<SqlDataStorageFormatException>(() => engine.OpenDatabaseAsync(testDatabase, CancellationToken.None).AsTask());

        // Assert
        refusal.Message.ShouldContain(storageFormat ? "uses storage format 2" : "uses data-storage format 7", Case.Sensitive);
        AssertUnchanged(before);
        await Should.ThrowAsync<SqlDataStorageFormatException>(() => engine.OpenDatabaseAsync(testDatabase, CancellationToken.None).AsTask());
        AssertUnchanged(before);
    }

    private async Task CreateDatabaseAsync(int? formatVersion)
    {
        var engine = CreateEngine();

        try
        {
            var database = await engine.CreateDatabaseAsync(testDatabase);
            await using (var session = await database.CreateSessionAsync())
            {
                await session.ExecuteAsync("CREATE TABLE events (id INT PRIMARY KEY, at TIMESTAMPTZ)");
                await session.ExecuteAsync("CREATE INDEX ix_at ON events (at)");
                await session.ExecuteAsync("INSERT INTO events VALUES (1, @a), (2, @b)",
                    new Dictionary<string, object?> { ["a"] = _instant, ["b"] = _instant.ToOffset(TimeSpan.FromHours(3)) });
            }

            if (formatVersion is { } version)
            {
                await database.Catalog.SetRecordSpaceFormatVersionAsync(version);
            }
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    private void RemoveCounterGeneration()
    {
        using var storage = OpenRawStorage();
        (PageId PageId, int SlotIndex)? location = null;
        long nextObjectId = 0;
        using (var iterator = SqlTestCatalog.Scan(storage))
        {
            while (iterator.MoveNext())
            {
                var unit = iterator.Current;
                var reader = new DatabaseKeyReader(unit.Data.Span);
                int kind = reader.ReadInt32();
                if (kind == 2)
                {
                    location.ShouldBeNull();
                    location = (unit.PageId, unit.SlotIndex);
                    nextObjectId = reader.ReadInt64();
                }
            }
        }

        location.HasValue.ShouldBeTrue();
        var counter = new DatabaseKeyWriter();
        counter.AppendInt32(2).AppendInt64(nextObjectId);
        using var transaction = storage.BeginTransaction();
        var persisted = location.GetValueOrDefault();
        SqlTestCatalog.Update(storage, transaction, persisted.PageId, persisted.SlotIndex, counter.ToArray());
        transaction.Commit();
    }

    /// <summary>
    /// Reads every file under the engine root, keyed by its relative path.
    /// </summary>
    private Dictionary<string, byte[]> Snapshot()
        => Directory.GetFiles(_rootPath, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(_rootPath, path), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);

    private void AssertUnchanged(Dictionary<string, byte[]> before)
    {
        var after = Snapshot();
        after.Keys.Order(StringComparer.OrdinalIgnoreCase).ShouldBe(before.Keys.Order(StringComparer.OrdinalIgnoreCase));

        foreach (var (path, bytes) in before)
        {
            AssertSameBytes(after[path], bytes, $"'{path}'");
        }
    }

    private static void AssertSameBytes(byte[] after, byte[] before, string what)
        => after.AsSpan().SequenceEqual(before).ShouldBeTrue($"The {what} was modified by the refused open.");

    private SqlStorage OpenRawStorage()
    {
        string path = Path.Combine(_rootPath, testDatabase, "sql");
        return SqlStorage.Open(StorageStream.FromFile(path + ".dat", FileMode.Open, FileShare.Read),
            StorageStream.FromFile(path + ".log", FileMode.Open, FileShare.Read),
            StorageStream.FromFile(path + ".bak", FileMode.Open, FileShare.Read), checkpointOnOpen: false);
    }

    private static async Task<int[]> IdsAsync(SqlDatabaseSession session, string sql, object parameter)
    {
        await using var result = (await session.ExecuteAsync(sql, new Dictionary<string, object?> { ["p"] = parameter }))
            .ShouldBeAssignableTo<DatabaseResultSet>();
        var ids = new List<int>();
        await foreach (var row in result!.GetRowsAsync())
        {
            ids.Add((int)row.GetValue(0)!);
        }
        return [.. ids];
    }
}
