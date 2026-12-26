using System;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace because each model supplies its own engine.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    [Fact(DisplayName = "Cohesion Test [Database] - Other databases are opened, created and dropped while one still opens")]
    public async Task OpenDatabaseAsync_AnotherDatabaseOpens_ShouldNotWait()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string slow = await CreateDatabasesAsync(root, "other");
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(guard.Token);
            using var pause = new OpenPause(slow, guard.Token);
            var opening = engine.OpenDatabaseAsync(slow, guard.Token).AsTask();
            await pause.Entered.WaitAsync(guard.Token);

            // Act
            var other = await engine.OpenDatabaseAsync("other", guard.Token).AsTask().WaitAsync(guard.Token);
            int read = await ReadDataAsync(other);
            var created = await engine.CreateDatabaseAsync("created", guard.Token).AsTask().WaitAsync(guard.Token);
            await WriteDataAsync(created);
            await engine.DropDatabaseAsync("other", guard.Token).AsTask().WaitAsync(guard.Token);
            bool found = engine.TryGetDatabase(slow, out _);
            bool endedEarly = opening.IsCompleted;
            pause.Release();
            var opened = await opening.WaitAsync(guard.Token);

            // Assert
            read.ShouldBe(7);
            found.ShouldBeFalse();
            endedEarly.ShouldBeFalse();
            (await ReadDataAsync(opened)).ShouldBe(7);
            (await ReadDataAsync(created)).ShouldBe(7);
            Directory.Exists(Path.Combine(root, "other")).ShouldBeFalse();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Callers of one database share its open, also when one of them leaves")]
    public async Task OpenDatabaseAsync_ManyCallers_ShouldShareOneOpen()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var caller = new CancellationTokenSource();
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string slow = await CreateDatabasesAsync(root);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(guard.Token);
            using var pause = new OpenPause(slow, guard.Token);
            var leaving = engine.OpenDatabaseAsync(slow, caller.Token).AsTask();
            var staying = engine.OpenDatabaseAsync(slow.ToUpperInvariant(), guard.Token).AsTask();
            await pause.Entered.WaitAsync(guard.Token);

            // Act
            caller.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(async () => await leaving.WaitAsync(guard.Token));
            pause.Release();
            var opened = await staying.WaitAsync(guard.Token);

            // Assert
            pause.Count.ShouldBe(1);
            opened.ShouldBeSameAs(await engine.OpenDatabaseAsync(slow, guard.Token));
            (await ReadDataAsync(opened)).ShouldBe(7);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A create or drop of a database waits for its open")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateOrDrop_SameDatabaseOpens_ShouldWaitForIt(bool drop)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string slow = await CreateDatabasesAsync(root);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(guard.Token);
            using var pause = new OpenPause(slow, guard.Token);
            var opening = engine.OpenDatabaseAsync(slow, guard.Token).AsTask();
            await pause.Entered.WaitAsync(guard.Token);

            // Act
            Task next = drop
                ? engine.DropDatabaseAsync(slow, guard.Token).AsTask()
                : engine.CreateDatabaseAsync(slow, guard.Token).AsTask();
            bool waited = !next.IsCompleted && Directory.Exists(Path.Combine(root, slow));
            pause.Release();
            var failure = await Record.ExceptionAsync(async () => await next.WaitAsync(guard.Token));

            // Assert
            waited.ShouldBeTrue();
            if (drop)
            {
                // The drop can close the database before the caller of the open has seen it.
                failure.ShouldBeNull();
                if (await Record.ExceptionAsync(async () => await opening.WaitAsync(guard.Token)) is { } dropped)
                {
                    dropped.ShouldBeOfType<DatabaseNotFoundException>();
                }
                else
                {
                    await Should.ThrowAsync<ObjectDisposedException>(async () => await (await opening).CreateSessionAsync());
                }

                Directory.Exists(Path.Combine(root, slow)).ShouldBeFalse();
            }
            else
            {
                failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK03001");
                (await ReadDataAsync(await opening.WaitAsync(guard.Token))).ShouldBe(7);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - The engine's disposal waits for an open that runs, and the files are free afterwards")]
    public async Task DisposeAsync_DatabaseOpens_ShouldEndItAndReleaseTheFiles()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string slow = await CreateDatabasesAsync(root);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            var engine = await builder.BuildAsync(guard.Token);
            using var pause = new OpenPause(slow, guard.Token);
            var opening = engine.OpenDatabaseAsync(slow, guard.Token).AsTask();
            await pause.Entered.WaitAsync(guard.Token);

            // Act
            var disposing = engine.DisposeAsync().AsTask();
            await Should.ThrowAsync<ObjectDisposedException>(async () => await engine.OpenDatabaseAsync(slow, guard.Token));
            bool endedEarly = disposing.IsCompleted;
            pause.Release();
            await disposing.WaitAsync(guard.Token);

            // Assert: the open either succeeded, and the disposal closed its database, or it was
            // cancelled and closed the database itself.
            endedEarly.ShouldBeFalse();
            var failure = await Record.ExceptionAsync(async () => await opening.WaitAsync(guard.Token));
            if (failure is null) { await Should.ThrowAsync<ObjectDisposedException>(async () => await (await opening).CreateSessionAsync()); }
            else { failure.ShouldBeOfType<ObjectDisposedException>(); }
            var again = CreateBuilder();
            again.Options.RootPath = root;
            await using var next = await again.BuildAsync(guard.Token);
            (await ReadDataAsync(await next.OpenDatabaseAsync(slow, guard.Token))).ShouldBe(7);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Every caller that reopens an offline database gets the same new instance")]
    public async Task OpenDatabaseAsync_OfflineManyCallers_ShouldReplaceItOnce()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string name = await CreateDatabasesAsync(root);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(guard.Token);
            var current = await engine.OpenDatabaseAsync(name, guard.Token);
            for (int round = 0; round < 5; round++)
            {
                var offline = current;
                offline.DataStorage.TakeOffline(StorageOfflineCause.CheckpointFailures, "Checkpoint failed.", new IOException("disk")).ShouldBeTrue();

                // Act: the new instance can use the files only after the old one has let go of them.
                var opened = await Task.WhenAll(Enumerable.Range(0, 4)
                    .Select(_ => Task.Run(async () => await engine.OpenDatabaseAsync(name, guard.Token)))).WaitAsync(guard.Token);

                // Assert
                current = opened[0];
                opened.ShouldAllBe(database => ReferenceEquals(database, current));
                current.ShouldNotBeSameAs(offline);
                await Should.ThrowAsync<ObjectDisposedException>(async () => await offline.CreateSessionAsync());
                (await ReadDataAsync(current)).ShouldBe(7);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [LinkTheory(DisplayName = "Cohesion Test [Database] - Two names of one directory are refused as in use, also while the first one opens")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_TwoNamesOfOneDirectory_ShouldRefuseTheSecond(bool opens)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string first = await CreateDatabasesAsync(root);
            CreateDirectoryLink(Path.Combine(root, "linked"), Path.Combine(root, first));
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(guard.Token);
            using var pause = new OpenPause(first, guard.Token);
            if (!opens) { pause.Release(); }
            var opening = engine.OpenDatabaseAsync(first, guard.Token).AsTask();
            await pause.Entered.WaitAsync(guard.Token);
            if (!opens) { await opening; }

            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(
                async () => await engine.OpenDatabaseAsync("linked", guard.Token).AsTask().WaitAsync(guard.Token));
            pause.Release();

            // Assert
            AssertBusy(failure, "linked");
            (await ReadDataAsync(await opening.WaitAsync(guard.Token))).ShouldBe(7);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Many callers create, open, close and drop many databases at once")]
    public async Task Databases_ManyCallers_ShouldKeepEveryRow()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            builder.Options.BufferPoolCapacity = 256L * 8192;
            await using var engine = await builder.BuildAsync(guard.Token);

            // Act: two callers for each name, so that opens join, wait for closes and run side by side.
            await Task.WhenAll(Enumerable.Range(0, 6).Select(number => Task.Run(async () =>
            {
                string name = "many-" + number;
                for (int round = 0; round < 3; round++)
                {
                    await WriteDataAsync(await engine.CreateDatabaseAsync(name, guard.Token));
                    for (int reopen = 0; reopen < 2; reopen++)
                    {
                        engine.TryGetDatabase(name, out var open).ShouldBeTrue();
                        await open!.DisposeAsync();
                        var opened = await Task.WhenAll(
                            Task.Run(async () => await engine.OpenDatabaseAsync(name, guard.Token)),
                            Task.Run(async () => await engine.OpenDatabaseAsync(name, guard.Token)));
                        opened[1].ShouldBeSameAs(opened[0]);
                        (await ReadDataAsync(opened[0])).ShouldBe(7);
                    }

                    if (round < 2) { await engine.DropDatabaseAsync(name, guard.Token); }
                }
            }))).WaitAsync(guard.Token);

            // Assert
            engine.OpenDatabases.Select(database => database.Name.ToString()).Order()
                .ShouldBe(Enumerable.Range(0, 6).Select(number => "many-" + number));
            engine.FailedOpens.ShouldBeEmpty();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A login for one database gets in while the server still opens another one")]
    public async Task Handshake_AnotherDatabaseOpens_ShouldLetTheLoginIn()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string slow = await CreateDatabasesAsync(root, "other");
            await using var listener = new InMemoryConnectionListener();
            var builder = CreateBuilder().AddServer(options =>
            {
                options.Listener = listener;
                options.AuthenticationTimeout = Timeout.InfiniteTimeSpan;
            });
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(guard.Token);
            await engine.Servers.Single().StartAsync(guard.Token);
            using var pause = new OpenPause(slow, guard.Token);
            var waiting = Peer.LoginAsync(listener, slow, guard.Token);
            await pause.Entered.WaitAsync(guard.Token);

            // Act
            var login = await Peer.LoginAsync(listener, "other", guard.Token);
            bool endedEarly = waiting.IsCompleted;
            pause.Release();

            // Assert
            login.ShouldBe((null, null, null));
            endedEarly.ShouldBeFalse();
            (await waiting).ShouldBe((null, null, null));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // Creates one database with a name that no other test uses, and others, each with a row.
    private static async Task<string> CreateDatabasesAsync(string root, params string[] others)
    {
        string name = "slow-" + Guid.NewGuid().ToString("N");
        var builder = CreateBuilder();
        builder.Options.RootPath = root;
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await WriteDataAsync(await engine.CreateDatabaseAsync(name, CancellationToken.None));
        foreach (string other in others)
        {
            await WriteDataAsync(await engine.CreateDatabaseAsync(other, CancellationToken.None));
        }

        return name;
    }

    /// <summary>
    /// Holds the open of one database on its thread, at the event that recovery writes when it has
    /// read the journal. The files are held by then, and the database is not registered.
    /// </summary>
    private sealed class OpenPause : EventListener
    {
        private readonly string _name;
        private readonly CancellationToken _guard;
        private readonly ManualResetEventSlim _release = new();
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _count;

        internal OpenPause(string name, CancellationToken guard)
        {
            _name = name;
            _guard = guard;
            var source = EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Transactions");
            EnableEvents(source, EventLevel.Informational);
        }

        internal Task Entered => _entered.Task;
        internal int Count => Volatile.Read(ref _count);
        internal void Release() => _release.Set();

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventName != "RecoveryAnalyzed" || _name is null
                || !string.Equals(eventData.Payload![0] as string, _name, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Interlocked.Increment(ref _count);
            _entered.TrySetResult();
            _release.Wait(_guard);
        }

        public override void Dispose()
        {
            _release.Set();
            base.Dispose();
        }
    }
}
