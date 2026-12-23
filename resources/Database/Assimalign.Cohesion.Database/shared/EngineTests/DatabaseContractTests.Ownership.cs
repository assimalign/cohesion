using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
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

    public static IEnumerable<object[]> CreationStops()
    {
        yield return ["data"];
        if (HasCatalog) { yield return ["catalog"]; }
        if (DataSet == "keyvalue") { yield return ["journal"]; }
        yield return ["open"];
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A second declaration and drop respect a live creator's files")]
    [MemberData(nameof(CreationStops))]
    public async Task BuildAsync_AnotherOwner_ShouldKeepEveryFile(string stop)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        try
        {
            // Arrange. Pause a real creator after a header write or the first journal drain.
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
                    // Header, statistics and the primary root. Registration has not started.
                    before[Path.Combine(pause.DirectoryPath, DataSet + ".dat")].Length.ShouldBe(3 * Page.Size);
                    var journal = before[Path.Combine(pause.DirectoryPath, DataSet + ".log")];
                    JournalFrames.Carries(journal, JournalRecordType.CommitTransaction).ShouldBeTrue();
                    before[Path.Combine(pause.DirectoryPath, DataSet + ".bak")].ShouldBeEmpty();
                }
                else if (stop != "open")
                {
                    string set = stop == "catalog" ? "catalog" : DataSet;
                    before[Path.Combine(pause.DirectoryPath, set + ".dat")].Length.ShouldBe(Page.Size);
                    before[Path.Combine(pause.DirectoryPath, set + ".log")].ShouldBeEmpty();
                    before[Path.Combine(pause.DirectoryPath, set + ".bak")].ShouldBeEmpty();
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
                AssertBusy(await Should.ThrowAsync<DatabaseException>(() => engine.DropDatabaseAsync("sales", token).AsTask()));
                AssertSnapshot(pause.DirectoryPath, before);
                foreach (var path in before.Keys.Where(path => !path.EndsWith(".create", StringComparison.Ordinal)))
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

    private static void AssertBusy(DatabaseException failure)
    {
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK06008");
        failure.Message.ShouldBe("Database 'sales' cannot be accessed because another engine or process is using or creating it. Close it there and retry.");
    }

    private static Dictionary<string, byte[]> Snapshot(string directory)
    {
        return Directory.GetFileSystemEntries(directory).ToDictionary(path => path, path =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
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
        internal TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal (StorageStream Data, StorageStream Journal, StorageStream Backup) OpenFiles(bool catalog)
        {
            Directory.CreateDirectory(_directory);
            string path = Path.Combine(_directory, catalog ? "catalog" : DataSet);
            var data = new PauseStream(path + ".dat", () =>
            {
                if (_stop != "journal" && catalog == (_stop == "catalog")) { Pause(); }
            });
            var journal = _stop == "journal"
                ? new StorageStream(new PauseStream(path + ".log", Pause))
                : StorageStream.FromFile(path + ".log", FileMode.CreateNew, FileShare.Read);
            var backup = StorageStream.FromFile(path + ".bak", FileMode.CreateNew, FileShare.Read);
            if (DataSet == "sql" && !catalog) { File.WriteAllText(Path.Combine(_directory, "sql.create"), "COHSQLCREATE1\n"); }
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
