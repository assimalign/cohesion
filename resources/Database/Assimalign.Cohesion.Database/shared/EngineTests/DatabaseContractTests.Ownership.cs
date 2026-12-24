using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

// Deviates from RootNamespace because each model supplies its own storage strategy.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    [Theory(DisplayName = "Cohesion Test [Database] - Open ignores unrelated entries while drop checks the entire directory")]
    [InlineData("file", false)]
    [InlineData("file", true)]
    [InlineData("directory", false)]
    [InlineData("directory", true)]
    public async Task Open_CompleteDatabaseWithUnrelatedEntry_ShouldPreserveIt(string kind, bool declared)
        => await CheckUnrelatedEntryAsync(kind, declared);

    [LinkTheory(DisplayName = "Cohesion Test [Database] - Open ignores an unrelated link while drop refuses it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_CompleteDatabaseWithUnrelatedLink_ShouldPreserveIt(bool declared)
        => await CheckUnrelatedEntryAsync("link", declared);

    private static async Task CheckUnrelatedEntryAsync(string kind, bool declared)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = await CreateFilesAsync(root);
            string extra = Path.Combine(directory, "unrelated");
            if (kind == "directory") { Directory.CreateDirectory(extra); }
            if (kind == "link") { File.CreateSymbolicLink(extra, Path.Combine(directory, DataSet + ".bak")); }
            using var writer = kind == "file" ? new FileStream(extra, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read) : null;
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            if (declared) { builder.AddDatabase("sales"); }

            // Act
            await using (var engine = await builder.BuildAsync(CancellationToken.None))
            {
                engine.TryGetDatabase("sales", out _).ShouldBe(declared);
                var database = await engine.OpenDatabaseAsync("sales", CancellationToken.None);
                database.Name.ToString().ShouldBe("Sales");
            }

            // Assert. A drop checks even the entries ignored when opening.
            var dropper = CreateBuilder();
            dropper.Options.RootPath = root;
            await using var other = await dropper.BuildAsync(CancellationToken.None);
            var before = Directory.GetFileSystemEntries(directory);
            var snapshot = kind == "link" ? Snapshot(directory) : null;
            before.ShouldContain(extra);
            var failure = await Should.ThrowAsync<DatabaseException>(() => other.DropDatabaseAsync("sales", CancellationToken.None).AsTask());
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(kind == "file" ? "CK06008" : "CK06004");
            Directory.GetFileSystemEntries(directory).ShouldBe(before, ignoreOrder: true);
            if (snapshot is not null)
            {
                new FileInfo(extra).LinkTarget.ShouldBe(Path.Combine(directory, DataSet + ".bak"));
                AssertSnapshot(directory, snapshot);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Another process can open a database only after its owner closes it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_OtherProcess_ShouldRespectTheOpenDatabase(bool declared)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var owner = await builder.BuildAsync(CancellationToken.None);
            var database = await owner.CreateDatabaseAsync("sales", CancellationToken.None);
            string directory = Path.Combine(root, "sales");
            var before = Snapshot(directory);

            // Act
            string answer = await FormatProbeCrash.ProbeOpenAsync(root, DataSet, declared);

            // Assert
            answer.ShouldBe("REFUSED CK06008");
            AssertSnapshot(directory, before);
            await WriteDataAsync(database);
            (await ReadDataAsync(database)).ShouldBe(7);
            await database.DisposeAsync();
            (await FormatProbeCrash.ProbeOpenAsync(root, DataSet, declared)).ShouldBe("OPENED");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - An open refused by any held file releases the rest of the set")]
    [MemberData(nameof(HeldFiles))]
    public async Task OpenDatabaseAsync_OneHeldFile_ShouldReleasePartialSet(string held)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = await CreateFilesAsync(root);
            var before = Snapshot(directory);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(CancellationToken.None);

            // Act
            DatabaseException failure;
            using (var handle = new FileStream(Path.Combine(directory, held), FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                failure = await Should.ThrowAsync<DatabaseException>(
                    () => engine.OpenDatabaseAsync("sales", CancellationToken.None).AsTask());
            }

            // Assert
            AssertBusy(failure);
            failure.InnerException.ShouldBeAssignableTo<IOException>();
            engine.TryGetDatabase("sales", out _).ShouldBeFalse();
            AssertSnapshot(directory, before);
            var database = await engine.OpenDatabaseAsync("sales", CancellationToken.None);
            database.Name.ToString().ShouldBe("Sales");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Read-only sets share with readers and exclude writers in both directions")]
    public async Task Open_ReadOnlyFiles_ShouldShareOnlyWithReaders()
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = await CreateFilesAsync(root);
            void WithFiles(bool readOnly, Action? action = null)
            {
                DatabaseFiles.Open("sales", directory, DataSet, create: false, readOnly,
                    out var data, out var journal, out var backup);
                using (data) using (journal) using (backup)
                {
                    data.CanWrite.ShouldBe(!readOnly);
                    journal.CanWrite.ShouldBe(!readOnly);
                    backup.CanWrite.ShouldBe(!readOnly);
                    action?.Invoke();
                }
            }

            // Act
            DatabaseException? refusedWriter = null, refusedReader = null;
            WithFiles(true, () => WithFiles(true, () =>
                refusedWriter = Should.Throw<DatabaseException>(() => WithFiles(false))));
            WithFiles(false, () => refusedReader = Should.Throw<DatabaseException>(() => WithFiles(true)));

            // Assert
            AssertBusy(refusedWriter.ShouldNotBeNull());
            AssertBusy(refusedReader.ShouldNotBeNull());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    public static IEnumerable<object[]> CreationStops()
    {
        yield return ["data"];
        if (PagesAtFirstCommit > 0) { yield return ["journal"]; }
        yield return ["open"];
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A second open, declaration and drop respect a live creator's files")]
    [MemberData(nameof(CreationStops))]
    public async Task BuildAsync_AnotherOwner_ShouldKeepEveryFile(string stop)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        try
        {
            // Arrange. Pause a real creator after page one or the first journal drain.
            var pause = new CreatePause(Path.Combine(root, "sales"), stop, token);
            var first = CreateBuilder();
            first.Options.RootPath = root;
            if (stop != "open") { first.Options.StorageStrategy = new PausedStrategy(pause); }
            first.AddDatabase("Sales");
            StorageId original;
            var starting = Task.Run(async () => await first.BuildAsync(token), token);
            try
            {
                if (stop == "open") { await starting; }
                else
                {
                    if (await Task.WhenAny(starting, pause.Reached.Task.WaitAsync(token)) == starting) { await starting; }
                    pause.Reached.Task.IsCompletedSuccessfully.ShouldBeTrue();
                }
                var before = Snapshot(pause.DirectoryPath);
                if (stop == "journal")
                {
                    before[Path.Combine(pause.DirectoryPath, DataSet + ".dat")].Length.ShouldBe(PagesAtFirstCommit * Page.Size);
                    var journal = before[Path.Combine(pause.DirectoryPath, DataSet + ".log")];
                    JournalFrames.Carries(journal, JournalRecordType.CommitTransaction).ShouldBeTrue();
                    before[Path.Combine(pause.DirectoryPath, DataSet + ".bak")].ShouldBeEmpty();
                }
                else if (stop != "open")
                {
                    var data = before[Path.Combine(pause.DirectoryPath, DataSet + ".dat")];
                    data.Length.ShouldBe(2 * Page.Size);
                    data.AsSpan(0, Page.Size).ContainsAnyExcept((byte)0).ShouldBeFalse();
                    data.AsSpan(Page.Size, Page.HeaderSize).ContainsAnyExcept((byte)0).ShouldBeTrue();
                    before[Path.Combine(pause.DirectoryPath, DataSet + ".log")].ShouldBeEmpty();
                    before[Path.Combine(pause.DirectoryPath, DataSet + ".bak")].ShouldBeEmpty();
                }

                // Act
                var second = CreateBuilder();
                second.Options.RootPath = root;
                second.AddDatabase("sales");
                var refusal = await Should.ThrowAsync<DatabaseException>(async () =>
                {
                    await using var unexpected = await second.BuildAsync(token);
                });

                // Assert
                AssertBusy(refusal);
                AssertSnapshot(pause.DirectoryPath, before);
                var dropper = CreateBuilder();
                dropper.Options.RootPath = root;
                await using var engine = await dropper.BuildAsync(token);
                AssertBusy(await Should.ThrowAsync<DatabaseException>(() => engine.OpenDatabaseAsync("sales", token).AsTask()));
                AssertSnapshot(pause.DirectoryPath, before);
                if (stop == "data")
                {
                    AssertBusy(await Should.ThrowAsync<DatabaseException>(() => engine.CreateDatabaseAsync("sales", token).AsTask()));
                    AssertSnapshot(pause.DirectoryPath, before);
                }
                AssertBusy(await Should.ThrowAsync<DatabaseException>(() => engine.DropDatabaseAsync("sales", token).AsTask()));
                AssertSnapshot(pause.DirectoryPath, before);
                foreach (var path in before.Keys)
                {
                    // A replacement with identical bytes would no longer have the creator's open handle.
                    Should.Throw<IOException>(() => { using var probe = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); });
                }
            }
            finally
            {
                pause.Resume.TrySetResult();
                await using var owner = await starting;
                original = (await owner.OpenDatabaseAsync("Sales", token)).DataStorage.Id;
            }

            var fresh = CreateBuilder();
            fresh.Options.RootPath = root;
            await using var reopened = await fresh.BuildAsync(token);
            var actual = await reopened.OpenDatabaseAsync("sales", token);
            actual.DataStorage.Id.ShouldBe(original);
            actual.Name.ToString().ShouldBe("Sales");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    public static IEnumerable<object[]> HeldFiles() => StorageFiles().Select(file => new object[] { file });

    [Theory(DisplayName = "Cohesion Test [Database] - One held file protects the entire interrupted directory")]
    [MemberData(nameof(HeldFiles))]
    public async Task BuildAsync_OneHeldFile_ShouldRefuseBeforeAnyRemoval(string held)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = Directory.CreateDirectory(Path.Combine(root, "sales")).FullName;
            foreach (var file in StorageFiles()) { File.WriteAllBytes(Path.Combine(directory, file), []); }
            var before = Snapshot(directory);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            builder.AddDatabase("sales");

            // Act
            using var owner = new FileStream(Path.Combine(directory, held), FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            {
                await using var unexpected = await builder.BuildAsync(CancellationToken.None);
            });

            // Assert
            AssertBusy(failure);
            AssertSnapshot(directory, before);
            var dropper = CreateBuilder();
            dropper.Options.RootPath = root;
            await using var engine = await dropper.BuildAsync(CancellationToken.None);
            AssertBusy(await Should.ThrowAsync<DatabaseException>(() => engine.DropDatabaseAsync("sales", CancellationToken.None).AsTask()));
            AssertSnapshot(directory, before);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>
    /// Inspecting a small primary can meet an exclusive lease. A larger file needs only the listing.
    /// </summary>
    /// <param name="pages">The number of pages left in the primary.</param>
    [Theory(DisplayName = "Cohesion Test [Database] - A held primary missing its journal reports contention only when the first look is required")]
    [InlineData(2)]
    [InlineData(3)]
    public async Task OpenDatabaseAsync_HeldPrimaryMissingJournal_ShouldPreserveFiles(int pages)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = await CreateFilesAsync(root);
            string path = Path.Combine(directory, DataSet + ".dat");
            using (var file = File.OpenWrite(path)) { file.SetLength(pages * Page.Size); }
            File.Delete(Path.ChangeExtension(path, ".log"));
            var before = Snapshot(directory);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(CancellationToken.None);

            // Act
            DatabaseException failure;
            using (var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                failure = await Should.ThrowAsync<DatabaseException>(
                    () => engine.OpenDatabaseAsync("Sales", CancellationToken.None).AsTask());
            }

            // Assert
            if (pages == 2) { AssertBusy(failure, "Sales"); }
            else { AssertRemedy(failure, "data-only"); }
            AssertSnapshot(directory, before);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void AssertBusy(DatabaseException failure, string name = "sales")
    {
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK06008");
        failure.Message.ShouldBe($"Database '{name}' cannot be accessed because another engine or process is using or creating it. Close it there and retry.");
    }

    private static Dictionary<string, byte[]> Snapshot(string directory)
    {
        return Directory.GetFileSystemEntries(directory).ToDictionary(path => path, path =>
        {
            using var stream = HeldFile.Open(path);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        });
    }

    private static void AssertSnapshot(string directory, Dictionary<string, byte[]> before)
    {
        var after = Snapshot(directory);
        after.Keys.ShouldBe(before.Keys, ignoreOrder: true);
        foreach (var (path, bytes) in before) { after[path].ShouldBe(bytes); }
    }

    /// <summary>
    /// A memory engine cannot sync, so both attempts must reach the policy check
    /// instead of finding a file set claimed by the failed first attempt.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - A refused memory create releases its file set for the next attempt")]
    public async Task CreateDatabaseAsync_UnsupportedMemorySync_ShouldReleaseFileClaim()
    {
        // Arrange
        var builder = CreateBuilder();
        builder.Options.Durability = StorageCommitDurability.Synchronous;
        await using var engine = await builder.BuildAsync(CancellationToken.None);

        // Act
        var first = await Should.ThrowAsync<NotSupportedException>(
            () => engine.CreateDatabaseAsync("sales", CancellationToken.None).AsTask());
        var second = await Should.ThrowAsync<NotSupportedException>(
            () => engine.CreateDatabaseAsync("sales", CancellationToken.None).AsTask());

        // Assert
        first.Message.ShouldContain(nameof(StorageCommitDurability.Synchronous), Case.Sensitive);
        second.Message.ShouldBe(first.Message);
        engine.TryGetDatabase("sales", out _).ShouldBeFalse();
    }

    /// <summary>
    /// Either initial sync can fail before an engine has a storage to publish.
    /// </summary>
    /// <param name="sync">The one-based sync that fails.</param>
    [Theory(DisplayName = "Cohesion Test [Database] - A failed creation sync releases every handle and the database name")]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CreateDatabaseAsync_InitialSyncFails_ShouldReleaseFilesAndName(int sync)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = Path.Combine(root, "sales");
            var pause = new CreatePause(directory, "sync", CancellationToken.None) { FailSync = sync };
            var builder = CreateBuilder();
            builder.Options.StorageStrategy = new PausedStrategy(pause);
            await using var engine = await builder.BuildAsync(CancellationToken.None);

            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(
                () => engine.CreateDatabaseAsync("Sales", CancellationToken.None).AsTask());

            // Assert
            AssertStorageFailure(failure, create: true).ShouldBeOfType<StorageOfflineException>();
            pause.Syncs.ShouldBe(sync);
            engine.TryGetDatabase("sales", out _).ShouldBeFalse();
            foreach (string file in StorageFiles())
            {
                using var released = new FileStream(Path.Combine(directory, file), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }

            StorageId original = sync == 2 ? InitialStorageId(directory) : default;
            // The engine can immediately use the same name with fresh memory files.
            await engine.CreateDatabaseAsync("Sales", CancellationToken.None);
            engine.TryGetDatabase("sales", out _).ShouldBeTrue();

            // A declaration against the files that reached disk can also complete.
            var retry = CreateBuilder();
            retry.Options.RootPath = root;
            retry.AddDatabase("Sales");
            await using var reopened = await retry.BuildAsync(CancellationToken.None);
            reopened.TryGetDatabase("sales", out _).ShouldBeTrue();
            if (sync == 2)
            {
                var actual = (await reopened.OpenDatabaseAsync("sales", CancellationToken.None)).DataStorage.Id;
                if (UnfinishedGeneration == 1) { actual.ShouldNotBe(original); }
                else { actual.ShouldBe(original); }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static StorageId InitialStorageId(string directory)
    {
        var files = Snapshot(directory);
        byte[] data = files[Path.Combine(directory, DataSet + ".dat")];
        data.Length.ShouldBe(2 * Page.Size);
        StorageHeaderSlotFormat.TryReadSlot(data, 0, out var slot).ShouldBeTrue();
        slot.Generation.ShouldBe(1L);
        data.AsSpan(StorageHeaderSlotFormat.Slot1Offset, StorageHeaderSlotFormat.SlotSize).ContainsAnyExcept((byte)0).ShouldBeFalse();
        data.AsSpan(Page.Size + Page.HeaderSize).ContainsAnyExcept((byte)0).ShouldBeFalse();
        files[Path.Combine(directory, DataSet + ".log")].ShouldBeEmpty();
        files[Path.Combine(directory, DataSet + ".bak")].ShouldBeEmpty();
        // The storage id occupies bytes 16 through 31 of StorageFileHeader.
        var id = new Guid(data.AsSpan(Page.HeaderSize + 16, 16));
        id.ShouldNotBe(Guid.Empty);
        return id;
    }

    /// <summary>
    /// A generation-one header alone completes creation only in models without a bootstrap commit.
    /// </summary>
    /// <param name="operation">The ordinary open, undeclared create or declaration that finds the files.</param>
    [Theory(DisplayName = "Cohesion Test [Database] - A failed second sync leaves the model's initial generation")]
    [InlineData("open")]
    [InlineData("create")]
    [InlineData("declare")]
    public async Task Provision_SecondSyncFailed_ShouldRespectTheModelBootstrap(string operation)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = Path.Combine(root, "sales");
            var pause = new CreatePause(directory, "sync", CancellationToken.None) { FailSync = 2 };
            var first = CreateBuilder();
            first.Options.StorageStrategy = new PausedStrategy(pause);
            await using (var engine = await first.BuildAsync(CancellationToken.None))
            {
                var failure = await Should.ThrowAsync<DatabaseException>(() => engine.CreateDatabaseAsync("Sales", CancellationToken.None).AsTask());
                AssertStorageFailure(failure, create: true).ShouldBeOfType<StorageOfflineException>();
            }
            var original = InitialStorageId(directory);
            var before = Snapshot(directory);
            if (UnfinishedGeneration == 0)
            {
                // The creation is complete and as small as a restartable one, so only
                // the header in the held file can overrule a stale first look.
                DatabaseCreation.InspectFiles("Sales", directory, DataSet, create: true, declared: true,
                    unfinishedGeneration: UnfinishedGeneration, refuse: static (_, _) => throw new InvalidOperationException(),
                    reportMissingPrimary: false, mayRestart: true);
                AssertSnapshot(directory, before);
            }
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            if (operation == "declare") { builder.AddDatabase("Sales"); }

            // Act
            await using var retry = await builder.BuildAsync(CancellationToken.None);

            // Assert
            if (operation == "declare" || operation == "open" && UnfinishedGeneration == 0)
            {
                retry.TryGetDatabase("Sales", out _).ShouldBe(operation == "declare");
                var database = await retry.OpenDatabaseAsync("Sales", CancellationToken.None);
                if (UnfinishedGeneration == 1) { database.DataStorage.Id.ShouldNotBe(original); }
                else { database.DataStorage.Id.ShouldBe(original); }
                return;
            }
            var refusal = await Should.ThrowAsync<DatabaseException>(() => operation == "open"
                ? retry.OpenDatabaseAsync("Sales", CancellationToken.None).AsTask()
                : retry.CreateDatabaseAsync("Sales", CancellationToken.None).AsTask());
            if (UnfinishedGeneration == 1) { AssertRemedy(refusal, "page-one-sidecars"); }
            else { refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK03001"); }
            AssertSnapshot(directory, before);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>
    /// The held files take precedence when a creator finishes after the first look.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - A stale unfinished classification cannot remove a completed database")]
    public async Task InspectFiles_CreatorFinishedBeforeLease_ShouldKeepTheDatabase()
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var first = CreateBuilder();
            first.Options.RootPath = root;
            StorageId original;
            await using (var engine = await first.BuildAsync(CancellationToken.None))
            {
                var database = await engine.CreateDatabaseAsync("Sales", CancellationToken.None);
                original = database.DataStorage.Id;
                await WriteDataAsync(database);
            }
            var directory = Path.Combine(root, "sales");
            var before = Snapshot(directory);

            // Act
            DatabaseCreation.InspectFiles("Sales", directory, DataSet, create: true, declared: true,
                unfinishedGeneration: UnfinishedGeneration, refuse: static (_, _) => throw new InvalidOperationException(),
                reportMissingPrimary: CreationRefusalCode(true, false) == "CK06004", mayRestart: true);

            // Assert
            AssertSnapshot(directory, before);
            foreach (bool declared in new[] { false, true })
            {
                var builder = CreateBuilder();
                builder.Options.RootPath = root;
                if (declared) { builder.AddDatabase("Sales"); }
                await using var engine = await builder.BuildAsync(CancellationToken.None);
                engine.TryGetDatabase("sales", out _).ShouldBe(declared);
                var database = await engine.OpenDatabaseAsync("sales", CancellationToken.None);
                database.DataStorage.Id.ShouldBe(original);
                (await ReadDataAsync(database)).ShouldBe(7);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class CreatePause
    {
        private readonly string _directory;
        private readonly string _stop;
        private readonly CancellationToken _token;

        internal CreatePause(string directory, string stop, CancellationToken token)
        {
            _directory = directory;
            _stop = stop;
            _token = token;
        }

        internal string DirectoryPath => _directory;
        internal int FailSync { get; init; }
        internal int Syncs { get; private set; }
        internal StorageCommitDurability? Durability => FailSync == 0 ? StorageCommitDurability.None : null;
        internal byte[]? InitialPages { get; private set; }
        internal TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal (StorageStream Data, StorageStream Journal, StorageStream Backup) OpenFiles()
        {
            Directory.CreateDirectory(_directory);
            string path = Path.Combine(_directory, DataSet);
            if (_stop == "sync")
            {
                if (Syncs != 0)
                {
                    return (StorageStream.FromInMemory(), StorageStream.FromInMemory(), StorageStream.FromInMemory());
                }
                var faults = new DeviceFaults
                {
                    BeforeDataSync = () =>
                    {
                        if (++Syncs == FailSync) { throw new IOException("Creation sync failed."); }
                    }
                };
                return (new StorageStream(faults.WrapData(StorageStream.FromFile(path + ".dat", FileMode.CreateNew, FileShare.Read))),
                    StorageStream.FromFile(path + ".log", FileMode.CreateNew, FileShare.Read),
                    StorageStream.FromFile(path + ".bak", FileMode.CreateNew, FileShare.Read));
            }
            var data = new PauseStream(path + ".dat", () =>
            {
                if (_stop == "data") { Pause(); }
                if (_stop == "capture" && InitialPages is null)
                {
                    using var file = new FileStream(path + ".dat", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    InitialPages = new byte[file.Length];
                    file.ReadExactly(InitialPages);
                }
            });
            var journal = _stop == "journal"
                ? new StorageStream(new PauseStream(path + ".log", Pause))
                : StorageStream.FromFile(path + ".log", FileMode.CreateNew, FileShare.Read);
            var backup = StorageStream.FromFile(path + ".bak", FileMode.CreateNew, FileShare.Read);
            return (new StorageStream(data), journal, backup);
        }

        private void Pause()
        {
            if (Reached.TrySetResult()) { Resume.Task.Wait(_token); }
        }
    }

    private sealed class PauseStream : FileStream
    {
        private readonly Action _written;

        internal PauseStream(string path, Action written)
            : base(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, bufferSize: 1)
        {
            _written = written;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            base.Write(buffer);
            _written();
        }
    }
}
