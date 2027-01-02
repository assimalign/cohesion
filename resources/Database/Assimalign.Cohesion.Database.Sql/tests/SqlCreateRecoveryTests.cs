using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises the durable prefixes of a creation and the proof of its completion.
/// </summary>
public sealed partial class SqlCreateRecoveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;

    /// <inheritdoc />
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - File creation publishes the constructed database and storage without reopening")]
    public async Task CreateDatabaseAsync_FileStorage_ShouldPublishTheConstructedInstance()
    {
        // Arrange
        var token = TestTimeout.Token();
        await using var engine = SqlDatabaseEngine.Create("publish", new() { RootPath = _root });
        SqlDatabase? constructed = null;
        SqlStorage? data = null;
        int constructions = 0;
        engine.BeforeProvisioning = instance =>
        {
            constructed ??= instance;
            data ??= instance.DataStorage;
            constructions++;
        };

        // Act
        var created = await engine.CreateDatabaseAsync("sales", token);

        // Assert
        constructions.ShouldBe(1);
        created.ShouldBeSameAs(constructed);
        created.DataStorage.ShouldBeSameAs(data);
        engine.GetStorageSnapshot().ShouldHaveSingleItem().ShouldBeSameAs(data);
        Directory.GetFiles(Path.Combine(_root, "sales")).Select(Path.GetFileName).Order().ShouldBe(["sql.bak", "sql.dat", "sql.log"]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Declared creation recovers a fault after the initial pages are written")]
    public async Task CreateDatabaseAsync_StorageCreationInterrupted_ShouldRecoverCrashImage()
    {
        // Arrange
        var token = TestTimeout.Token();
        var strategy = new CrashCaptureSqlStorageStrategy();
        CrashCaptureSqlStorageStrategy? crashed = null;
        strategy.StorageCreated = () =>
        {
            crashed = strategy.CaptureDurableImages();
            throw new IOException("Injected create interruption.");
        };
        await using var first = SqlDatabaseEngine.Create("interrupted", new() { StorageStrategy = strategy });

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => first.CreateDatabaseAsync("sales", token).AsTask());
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06041");
        failure.InnerException.ShouldBeOfType<IOException>().Message.ShouldBe("Injected create interruption.");
        var builder = SqlDatabaseEngine.CreateBuilder("next");
        builder.Options.StorageStrategy = crashed.ShouldNotBeNull();
        builder.AddDatabase("sales");
        await using var next = await builder.BuildAsync(token);
        var recovered = await next.OpenDatabaseAsync("sales", token);

        // Assert
        AssertCreated(recovered, Collation.Binary);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Application Build resumes creation before running the declaration's script")]
    [InlineData("empty")]
    [InlineData("collation")]
    [InlineData("dbo")]
    [InlineData("marker")]
    [InlineData("begin")]
    [InlineData("header")]
    public async Task Build_InterruptedCreate_ShouldRecoverAndProvisionBeforeReturning(string cut)
    {
        // Arrange
        var token = TestTimeout.Token();
        var image = await CaptureCreationAsync(cut, Collation.CaseInsensitive, StorageCommitDurability.Synchronous, token);
        WriteImage(image);
        var builder = Assimalign.Cohesion.Database.Hosting.DatabaseApplication.CreateBuilder();
        builder.AddSqlEngine("recover", sql =>
        {
            sql.Options.RootPath = _root;
            sql.AddDatabase("sales", database =>
            {
                database.DefaultCollation = Collation.CaseInsensitive;
                database.Script("seed", "CREATE TABLE orders (id INT PRIMARY KEY)");
            });
        });

        // Act
        await using var application = builder.Build(token);

        // Assert
        var engine = application.Context.GetEngine("recover").ShouldBeOfType<SqlDatabaseEngine>();
        engine.TryGetDatabase("sales", out SqlDatabase? database).ShouldBeTrue();
        AssertCreated(database!, Collation.CaseInsensitive);
        database!.Catalog.Tables.ShouldHaveSingleItem().Name.ShouldBe("orders");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Verify: an unfinished creation names working remedies and changes no files")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BuildAsync_VerifyUnfinishedCreation_ShouldGiveWorkingRemediesAsync(bool verifiedHeader, bool apply)
    {
        // Arrange
        var token = TestTimeout.Token();
        var image = await CaptureCreationAsync("empty", Collation.Binary, StorageCommitDurability.Synchronous, token);
        if (!verifiedHeader) { image.Data.AsSpan(0, Page.Size).Clear(); }
        WriteImage(image);
        var before = FormatProbeCrash.Snapshot(_root);
        var builder = SqlDatabaseEngine.CreateBuilder("verify");
        builder.Options.RootPath = _root;
        builder.AddDatabase("sales", database => database.Provisioning = SqlProvisioningMode.Verify);

        // Act
        var refusal = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            await using var unexpected = await builder.BuildAsync(token);
        });

        // Assert
        refusal.Message.ShouldBe("CS03103: SQL engine 'verify', database 'sales': creation did not finish. Verify mode cannot finish it. " +
            "Declare the database in Apply mode to complete creation.");
        refusal.InnerException.ShouldBeOfType<DatabaseNotFoundException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03401");
        FormatProbeCrash.AssertUnchanged(_root, before);
        if (apply)
        {
            await using var engine = await Declare(Collation.Binary).BuildAsync(token);
            await AssertUsableAfterRestartAsync(engine, await engine.OpenDatabaseAsync("sales", token), Collation.Binary, token);
        }
        else
        {
            await using var engine = SqlDatabaseEngine.Create("replace", new() { RootPath = _root });
            await engine.DropDatabaseAsync("sales", token);
            await AssertUsableAfterRestartAsync(engine, await engine.CreateDatabaseAsync("sales", token), Collation.Binary, token);
        }
    }

    /// <summary>
    /// Verify preserves the interrupted-drop remedy and the underlying diagnostic.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Verify: an interrupted drop retains its remedy and journal")]
    public async Task BuildAsync_VerifyInterruptedDrop_ShouldReportTheStorageRefusalAsync()
    {
        // Arrange
        var token = TestTimeout.Token();
        var image = await CaptureCreationAsync("checkpoint", Collation.Binary, StorageCommitDurability.Synchronous, token);
        image.Journal.ShouldNotBeEmpty();
        WriteImage(image);
        File.Delete(Path.Combine(_root, "sales", "sql.dat"));
        var before = FormatProbeCrash.Snapshot(_root);
        var builder = SqlDatabaseEngine.CreateBuilder("verify");
        builder.Options.RootPath = _root;
        builder.AddDatabase("sales", database => database.Provisioning = SqlProvisioningMode.Verify);

        // Act
        var refusal = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            await using var unexpected = await builder.BuildAsync(token);
        });

        // Assert
        var missing = refusal.InnerException.ShouldBeOfType<DatabaseNotFoundException>();
        missing.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK06004");
        missing.Message.ShouldBe("Database 'sales' has files without a data file. If the database was being dropped, " +
            "finish with DropDatabaseAsync on an engine that does not declare the database. Otherwise preserve " +
            "the files and restore the complete set from backup.");
        refusal.Message.ShouldBe($"CS03103: SQL engine 'verify', database 'sales': {missing.Message}");
        FormatProbeCrash.AssertUnchanged(_root, before);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - A declared resume installs its collation before the first text index")]
    [InlineData(false, "dbo")]
    [InlineData(true, "dbo")]
    [InlineData(false, "marker")]
    [InlineData(true, "marker")]
    public async Task BuildAsync_InterruptedWithAnotherCollation_ShouldUseDeclaredCollationAfterRestartAsync(bool initiallyInsensitive, string cut)
    {
        // Arrange
        var token = TestTimeout.Token();
        var initial = initiallyInsensitive ? Collation.CaseInsensitive : Collation.Binary;
        var requested = initiallyInsensitive ? Collation.Binary : Collation.CaseInsensitive;
        WriteImage(await CaptureCreationAsync(cut, initial, StorageCommitDurability.Synchronous, token));

        // Act
        await using (var declared = await Declare(requested).BuildAsync(token))
        {
            var resumed = await declared.OpenDatabaseAsync("sales", token);
            AssertCreated(resumed, requested);
            await using var session = await resumed.CreateSessionAsync(token);
            (await session.ExecuteAsync("CREATE TABLE contacts (name TEXT)", cancellationToken: token)).Status.ShouldBe(DatabaseResultStatus.Success);
            (await session.ExecuteAsync("CREATE INDEX ix_name ON contacts(name)", cancellationToken: token)).Status.ShouldBe(DatabaseResultStatus.Success);
            (await session.ExecuteAsync("INSERT INTO contacts VALUES ('Anne'), ('anne')", cancellationToken: token)).Status.ShouldBe(DatabaseResultStatus.Success);
        }

        // Assert
        await using var engine = SqlDatabaseEngine.Create("verify", new() { RootPath = _root });
        var opened = await engine.OpenDatabaseAsync("sales", token);
        AssertCreated(opened, requested);
        await using var reader = await opened.CreateSessionAsync(token);
        await using var rows = (await reader.ExecuteAsync("SELECT name FROM contacts WHERE name = 'anne'", cancellationToken: token))
            .ShouldBeAssignableTo<DatabaseResultSet>();
        int count = 0;
        await foreach (var row in rows!.GetRowsAsync(token))
        {
            if (requested == Collation.Binary) { row.GetValue(0).ShouldBe("anne"); }
            count++;
        }
        count.ShouldBe(requested == Collation.Binary ? 1 : 2);
        reader.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("seek:ix_name");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Repeated collation changes in a creation prefix use one page and the final declaration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_RepeatedCollationInterruptions_ShouldUseLatestRequestedOptionsAsync(bool initiallyInsensitive)
    {
        // Arrange
        var token = TestTimeout.Token();
        var initial = initiallyInsensitive ? Collation.CaseInsensitive : Collation.Binary;
        var requested = initiallyInsensitive ? Collation.Binary : Collation.CaseInsensitive;
        WriteImage(await CaptureCreationAsync("dbo", initial, StorageCommitDurability.Synchronous, token));
        using (var storage = new FileSystemSqlStorageStrategy(_root).OpenStorage("sales", resume: true))
        {
            SqlTestCatalog.Open(storage, requested);
            SqlTestCatalog.Open(storage, initial);
            storage.PageManager.PageCount.ShouldBe(2);
            storage.TakeOffline(StorageOfflineCause.RecoveryInterrupted, "Interrupted after collation.", new IOException());
        }

        // Act
        await using var engine = await Declare(requested).BuildAsync(token);
        var database = await engine.OpenDatabaseAsync("SALES", token);

        // Assert
        database.Name.ToString().ShouldBe("sales");
        AssertCreated(database, requested);
        database.DataStorage.PageManager.PageCount.ShouldBe(2);
    }

    private SqlDatabaseEngineBuilder Declare(Collation collation, StorageCommitDurability durability = StorageCommitDurability.Synchronous)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("declared");
        builder.Options.RootPath = _root;
        builder.Options.Durability = durability;
        builder.AddDatabase("sales", declaration => declaration.DefaultCollation = collation);
        return builder;
    }

    private static void AssertCreated(SqlDatabase database, Collation expected)
    {
        database.Catalog.RecordSpaceFormatVersion.ShouldBe(SqlRowCodec.RecordSpaceFormatVersion);
        database.Catalog.DefaultCollation.ShouldBe(expected);
        var schema = database.Catalog.Namespaces.ShouldHaveSingleItem();
        schema.Name.ShouldBe("dbo");
        schema.Owner.ShouldBe(DatabaseObjectOwner.Adhoc);
    }

    private void WriteImage((byte[] Data, byte[] Journal, byte[] Backup) image)
    {
        string directory = Directory.CreateDirectory(Path.Combine(_root, "sales")).FullName;
        File.WriteAllBytes(Path.Combine(directory, "sql.dat"), image.Data);
        File.WriteAllBytes(Path.Combine(directory, "sql.log"), image.Journal);
        File.WriteAllBytes(Path.Combine(directory, "sql.bak"), image.Backup);
    }

    // Keep the first image at each drain, before close or another checkpoint can change it.
    private static async Task<(byte[] Data, byte[] Journal, byte[] Backup)> CaptureCreationAsync(string cut, Collation collation,
        StorageCommitDurability durability, CancellationToken token)
    {
        var strategy = new CrashCaptureSqlStorageStrategy(durability);
        await using var engine = SqlDatabaseEngine.Create("bootstrap", new()
        {
            StorageStrategy = strategy, Durability = durability, CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromHours(1),
        });
        int optional = collation == Collation.Binary ? 0 : 1;
        int target = cut switch
        {
            "empty" => 0,
            "collation" when optional == 1 => 1,
            "dbo" => optional + 1,
            "marker" => optional + 2,
            "begin" or "torn" or "header" or "checkpoint" => optional + 3,
            _ => throw new ArgumentOutOfRangeException(nameof(cut)),
        };
        int drains = 0;
        int length = 0;
        (byte[] Data, byte[] Journal, byte[] Backup)? captured = null;
        strategy.StorageCreated = () =>
        {
            if (target == 0) { captured = strategy.GetDurableImage("sales"); }
        };
        strategy.DurableChanged = () =>
        {
            var image = strategy.GetDurableImage("sales");
            int end = JournalFrames.PhysicalEnd(image.Journal);
            int start = end < length ? 0 : length;
            length = end;
            if (start == length) { return; }
            var appended = image.Journal.AsSpan(start, length - start);
            if (JournalFrames.Carries(appended, JournalRecordType.CommitTransaction) ||
                JournalFrames.Carries(appended, JournalRecordType.Checkpoint))
            {
                if (++drains == target) { captured = image; }
            }
        };
        try { await engine.CreateDatabaseAsync("sales", collation, token); }
        finally
        {
            strategy.StorageCreated = null;
            strategy.DurableChanged = null;
        }
        drains.ShouldBe(optional + 3);
        var result = captured ?? throw new InvalidOperationException("Creation did not reach the requested drain.");
        if (cut is "header" or "checkpoint" or "torn")
        {
            // The last journal drain captures BEGIN. Only END writes slot one.
            result.Data = strategy.GetDurableImage("sales").Data;
            if (cut == "torn")
            {
                result.Data.AsSpan(StorageHeaderSlotFormat.Slot1Offset, StorageHeaderSlotFormat.SlotSize)
                    [StorageHeaderSlotFormat.LsnFloorOffset..].Clear();
            }
        }
        return result;
    }
}
