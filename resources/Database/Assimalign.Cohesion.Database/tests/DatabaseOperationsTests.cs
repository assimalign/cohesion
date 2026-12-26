using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Internal;

namespace Assimalign.Cohesion.Database.Tests;

public sealed class DatabaseOperationsTests : IAsyncLifetime
{
    private readonly CancellationTokenSource _guard = new(TimeSpan.FromSeconds(30));
    private readonly TestEngine _engine = new();
    private readonly ConcurrentDictionary<DatabaseName, PausedOpen> _opens = new();
    private readonly ConcurrentQueue<DatabaseName> _started = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var open in _opens.Values) { open.Result.TrySetCanceled(); }
        await _engine.DisposeAsync();
        _guard.Dispose();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Operations: opens of different names run side by side on threads of their own")]
    public async Task OpenAsync_TwoNames_ShouldRunSideBySide()
    {
        // Arrange: both opens block their thread until the other one has started.
        using var both = new Barrier(2);
        var threads = new ConcurrentBag<(int Id, bool Pooled)>();
        var operations = new DatabaseOperations(_engine, (name, _) =>
        {
            threads.Add((Environment.CurrentManagedThreadId, Thread.CurrentThread.IsThreadPoolThread));
            both.SignalAndWait(_guard.Token);
            return new ValueTask<DatabaseInstance>(new TestDatabase(name, _engine));
        }, 2);

        // Act
        var opened = await Task.WhenAll(operations.OpenAsync("one", _guard.Token), operations.OpenAsync("two", _guard.Token)).WaitAsync(_guard.Token);

        // Assert
        opened.Select(database => (string)database!.Name).ShouldBe(["one", "two"]);
        threads.Select(thread => thread.Id).Distinct().Count().ShouldBe(2);
        threads.ShouldAllBe(thread => !thread.Pooled);
        operations.WhenIdleAsync().IsCompleted.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Operations: an open that waited for its turn has its own caller's context and a large stack")]
    public async Task OpenAsync_InTheQueue_ShouldKeepTheContextOfItsCaller()
    {
        // Arrange: the end of the first open starts the second one.
        const int frames = 2560;
        var caller = new AsyncLocal<string>();
        var seen = new ConcurrentDictionary<DatabaseName, (string? Caller, int FramesLeft)>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = new DatabaseOperations(_engine, async (name, _) =>
        {
            seen[name] = (caller.Value, Descend(frames));
            await gate.Task.WaitAsync(_guard.Token);
            return new TestDatabase(name, _engine);
        }, 1);

        // Act
        caller.Value = "first";
        var first = operations.OpenAsync("one", _guard.Token);
        caller.Value = "second";
        var second = operations.OpenAsync("two", _guard.Token);
        gate.SetResult();
        await Task.WhenAll(first, second).WaitAsync(_guard.Token);

        // Assert: 2,560 frames of 4 KiB are more than the stack of an ordinary thread on any system.
        seen["one"].ShouldBe(("first", 0));
        seen["two"].ShouldBe(("second", 0));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Operations: every caller of one name shares its open")]
    public async Task OpenAsync_OneNameTwice_ShouldShareTheOpen()
    {
        // Arrange
        var operations = Create();
        var first = operations.OpenAsync("one", _guard.Token);
        var second = operations.OpenAsync("ONE", _guard.Token);
        var open = await StartedAsync("one");

        // Act
        open.Result.SetResult(new TestDatabase("one", _engine));

        // Assert
        (await first.WaitAsync(_guard.Token)).ShouldNotBeNull().ShouldBeSameAs(await second.WaitAsync(_guard.Token));
        _started.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Operations: opens beyond the limit wait in the order they came")]
    public async Task OpenAsync_BeyondTheLimit_ShouldStartInOrder()
    {
        // Arrange
        var operations = Create(limit: 2);
        DatabaseName[] names = ["one", "two", "three", "four", "five"];
        var opens = new List<Task<DatabaseInstance?>>();
        foreach (var name in names) { opens.Add(operations.OpenAsync(name, _guard.Token)); }
        await StartedAsync("one");
        await StartedAsync("two");
        int startedAtOnce = _started.Count;

        // Act: each end gives its turn to the next one, a failure too.
        (await StartedAsync("two")).Result.SetException(new IOException("unreadable"));
        await StartedAsync("three");
        (await StartedAsync("one")).Result.SetResult(new TestDatabase("one", _engine));
        await StartedAsync("four");
        (await StartedAsync("four")).Result.SetResult(new TestDatabase("four", _engine));
        await StartedAsync("five");
        (await StartedAsync("three")).Result.SetResult(new TestDatabase("three", _engine));
        (await StartedAsync("five")).Result.SetResult(new TestDatabase("five", _engine));

        // Assert
        await Should.ThrowAsync<IOException>(async () => await opens[1].WaitAsync(_guard.Token));
        await Task.WhenAll(opens[0], opens[2], opens[3], opens[4]).WaitAsync(_guard.Token);
        startedAtOnce.ShouldBe(2);
        _started.ToArray().Skip(2).ShouldBe([(DatabaseName)"three", "four", "five"]);
        operations.WhenIdleAsync().IsCompleted.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Operations: an open goes on while one caller waits, and the last one cancels it")]
    public async Task OpenAsync_CallersLeave_ShouldCancelWithTheLastOne()
    {
        // Arrange
        using var one = new CancellationTokenSource();
        using var two = new CancellationTokenSource();
        var operations = Create();
        var first = operations.OpenAsync("one", one.Token);
        var second = operations.OpenAsync("one", two.Token);
        var open = await StartedAsync("one");

        // Act
        one.Cancel();
        var left = await Should.ThrowAsync<OperationCanceledException>(async () => await first.WaitAsync(_guard.Token));
        bool canceledTooEarly = open.Token.IsCancellationRequested;
        bool canceledAtOnce = CancelWithoutInlining(two, open);
        bool endedBeforeTheOpen = second.IsCompleted;
        var third = operations.OpenAsync("one", _guard.Token);
        open.Result.SetCanceled(open.Token);

        // Assert: the last caller's call ends after the open, and nobody joins a cancelled open.
        var error = await Should.ThrowAsync<OperationCanceledException>(async () => await second.WaitAsync(_guard.Token));
        error.CancellationToken.ShouldBe(two.Token);
        left.CancellationToken.ShouldBe(one.Token);
        canceledTooEarly.ShouldBeFalse();
        canceledAtOnce.ShouldBeTrue();
        endedBeforeTheOpen.ShouldBeFalse();
        (await third.WaitAsync(_guard.Token)).ShouldBeNull();
        _started.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Operations: the last caller gets the database when the open succeeds in spite of the cancellation")]
    public async Task OpenAsync_SuccessAfterCancellation_ShouldReturnTheDatabase()
    {
        // Arrange
        using var caller = new CancellationTokenSource();
        var operations = Create();
        var opening = operations.OpenAsync("one", caller.Token);
        var open = await StartedAsync("one");
        caller.Cancel();
        await open.Canceled.WaitAsync(_guard.Token);
        var database = new TestDatabase("one", _engine);

        // Act
        open.Result.SetResult(database);

        // Assert
        (await opening.WaitAsync(_guard.Token)).ShouldBeSameAs(database);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Operations: a caller that leaves when its open starts cancels it")]
    public async Task OpenAsync_CanceledAtTheStart_ShouldCancelTheOpen()
    {
        // Arrange: the start of an open and the first wait of its caller race on two threads.
        const int rounds = 500;
        CancellationTokenSource caller = null!;
        int canceled = 0;
        var operations = new DatabaseOperations(_engine, (name, token) =>
        {
            caller.Cancel();
            if (token.IsCancellationRequested) { canceled++; }
            return ValueTask.FromCanceled<DatabaseInstance>(new CancellationToken(canceled: true));
        }, 1);

        for (int round = 0; round < rounds; round++)
        {
            using (caller = CancellationTokenSource.CreateLinkedTokenSource(_guard.Token))
            {
                // Act
                var left = await Should.ThrowAsync<OperationCanceledException>(async () => await operations.OpenAsync("one", caller.Token));

                // Assert
                left.CancellationToken.ShouldBe(caller.Token);
            }
        }
        canceled.ShouldBe(rounds);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Operations: a caller that was cancelled before never opens the files")]
    public async Task OpenAsync_CanceledToken_ShouldNotOpen()
    {
        // Arrange
        var operations = Create();
        var canceled = new CancellationToken(canceled: true);

        // Act
        var left = await Should.ThrowAsync<OperationCanceledException>(async () => await operations.OpenAsync("one", canceled).WaitAsync(_guard.Token));

        // Assert
        left.CancellationToken.ShouldBe(canceled);
        _started.ShouldBeEmpty();
        operations.WhenIdleAsync().IsCompleted.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Operations: a cancelled open that waits for its turn never starts")]
    public async Task OpenAsync_CanceledInTheQueue_ShouldNotStart()
    {
        // Arrange
        using var caller = new CancellationTokenSource();
        var operations = Create(limit: 1);
        var first = operations.OpenAsync("one", _guard.Token);
        var open = await StartedAsync("one");
        var second = operations.OpenAsync("two", caller.Token);
        var third = operations.OpenAsync("three", _guard.Token);

        // Act
        caller.Cancel();
        var left = await Should.ThrowAsync<OperationCanceledException>(async () => await second.WaitAsync(_guard.Token));
        operations.TryEnter("two").ShouldBeNull();
        operations.Exit("two");
        open.Result.SetResult(new TestDatabase("one", _engine));
        await first.WaitAsync(_guard.Token);

        // Assert
        (await StartedAsync("three")).Result.SetResult(new TestDatabase("three", _engine));
        await third.WaitAsync(_guard.Token);
        left.CancellationToken.ShouldBe(caller.Token);
        _started.ToArray().ShouldBe([(DatabaseName)"one", "three"]);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Operations: a name has one operation at a time")]
    public async Task TryEnter_NameTaken_ShouldReturnTheEndOfTheOperation()
    {
        // Arrange
        var operations = Create();
        operations.TryEnter("one").ShouldBeNull();

        // Act
        var ended = operations.TryEnter("ONE").ShouldNotBeNull();
        var opening = operations.OpenAsync("one", _guard.Token);
        bool endedTooEarly = ended.IsCompleted || opening.IsCompleted;
        operations.TryEnter("two").ShouldBeNull();
        operations.Exit("one");
        await ended.WaitAsync(_guard.Token);

        // Assert: the open did not run. Its caller looks again.
        (await opening.WaitAsync(_guard.Token)).ShouldBeNull();
        endedTooEarly.ShouldBeFalse();
        _started.ShouldBeEmpty();
        operations.TryEnter("one").ShouldBeNull();
        operations.Exit("one");
        operations.Exit("two");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Operations: a create or drop waits for the open of its name")]
    public async Task TryEnter_NameOpens_ShouldReturnTheEndOfTheOpen()
    {
        // Arrange
        var operations = Create();
        var opening = operations.OpenAsync("one", _guard.Token);
        var open = await StartedAsync("one");
        var ended = operations.TryEnter("one").ShouldNotBeNull();
        bool endedTooEarly = ended.IsCompleted;

        // Act
        open.Result.SetResult(new TestDatabase("one", _engine));
        await opening.WaitAsync(_guard.Token);
        await ended.WaitAsync(_guard.Token);

        // Assert
        endedTooEarly.ShouldBeFalse();
        operations.TryEnter("one").ShouldBeNull();
        operations.Exit("one");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Operations: a close refuses new and waiting operations, cancels opens and waits for the rest")]
    public async Task Close_OperationsRun_ShouldEndThemAll()
    {
        // Arrange: an open runs, one waits for its turn, and a create has a name.
        var operations = Create(limit: 1);
        var running = operations.OpenAsync("one", _guard.Token);
        var open = await StartedAsync("one");
        var waiting = operations.OpenAsync("two", _guard.Token);
        operations.TryEnter("three").ShouldBeNull();

        // Act
        operations.Close();
        var idle = operations.WhenIdleAsync();
        await open.Canceled.WaitAsync(_guard.Token);
        await Should.ThrowAsync<ObjectDisposedException>(async () => await waiting.WaitAsync(_guard.Token));
        open.Result.SetCanceled(open.Token);
        await Should.ThrowAsync<ObjectDisposedException>(async () => await running.WaitAsync(_guard.Token));
        bool idleTooEarly = idle.IsCompleted;
        operations.Exit("three");
        await idle.WaitAsync(_guard.Token);

        // Assert
        idleTooEarly.ShouldBeFalse();
        _started.Count.ShouldBe(1);
        Should.Throw<ObjectDisposedException>(() => operations.TryEnter("four"));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await operations.OpenAsync("four", _guard.Token));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Operations: many callers that open, leave, create and drop never leave a name taken")]
    public async Task Operations_ManyCallers_ShouldEndIdle()
    {
        // Arrange
        int running = 0;
        int most = 0;
        var perName = new ConcurrentDictionary<DatabaseName, int>();
        bool overlapped = false;
        var operations = new DatabaseOperations(_engine, async (name, token) =>
        {
            int now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            if (perName.AddOrUpdate(name, 1, static (_, count) => count + 1) != 1) { overlapped = true; }
            try
            {
                await Task.Delay(Random.Shared.Next(3), token);
                if (Random.Shared.Next(4) == 0) { throw new IOException("unreadable"); }
                return new TestDatabase(name, _engine);
            }
            finally
            {
                perName.AddOrUpdate(name, 0, static (_, count) => count - 1);
                Interlocked.Decrement(ref running);
            }
        }, 3);

        // Act
        await Task.WhenAll(Enumerable.Range(0, 16).Select(caller => Task.Run(async () =>
        {
            var random = new Random(caller);
            for (int index = 0; index < 200; index++)
            {
                DatabaseName name = "database-" + random.Next(6);
                if (random.Next(3) == 0)
                {
                    while (operations.TryEnter(name) is { } other) { await other; }
                    if (perName.AddOrUpdate(name, 1, static (_, count) => count + 1) != 1) { overlapped = true; }
                    await Task.Yield();
                    perName.AddOrUpdate(name, 0, static (_, count) => count - 1);
                    operations.Exit(name);
                    continue;
                }

                using var leave = new CancellationTokenSource();
                var opening = operations.OpenAsync(name, leave.Token);
                if (random.Next(3) == 0) { leave.Cancel(); }
                try { await opening; }
                catch (IOException) { }
                catch (OperationCanceledException) when (leave.IsCancellationRequested) { }
            }
        }))).WaitAsync(_guard.Token);

        // Assert
        overlapped.ShouldBeFalse();
        most.ShouldBeInRange(1, 3);
        operations.WhenIdleAsync().IsCompleted.ShouldBeTrue();
    }

    // Uses 4 KiB of stack for each frame and returns how many did not fit.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Descend(int frames)
    {
        if (frames == 0 || !RuntimeHelpers.TryEnsureSufficientExecutionStack()) { return frames; }
        Span<byte> frame = stackalloc byte[4096];
        frame[frames % frame.Length] = 1;
        int left = Descend(frames - 1);
        return frame[frames % frame.Length] == 1 ? left : -1;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen = Volatile.Read(ref target);
        while (value > seen)
        {
            int previous = Interlocked.CompareExchange(ref target, value, seen);
            if (previous == seen) { return; }
            seen = previous;
        }
    }

    // Cancels where no await resumes inline, as on a thread of a user interface, and returns whether
    // the open was cancelled when the call came back.
    private static bool CancelWithoutInlining(CancellationTokenSource caller, PausedOpen open)
    {
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new ForeignContext());
        try
        {
            caller.Cancel();
            return open.Token.IsCancellationRequested;
        }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
    }

    // A table whose opens stay in their core until the test ends them.
    private DatabaseOperations Create(int limit = 8) => new(_engine, (name, token) =>
    {
        var open = _opens.GetOrAdd(name, static _ => new PausedOpen());
        _started.Enqueue(name);
        open.Start(token);
        return new ValueTask<DatabaseInstance>(open.Result.Task.WaitAsync(_guard.Token));
    }, limit);

    private async Task<PausedOpen> StartedAsync(DatabaseName name)
    {
        var open = _opens.GetOrAdd(name, static _ => new PausedOpen());
        await open.Started.WaitAsync(_guard.Token);
        return open;
    }

    private sealed class ForeignContext : SynchronizationContext;

    private sealed class PausedOpen
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<DatabaseInstance> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Started => _started.Task;
        public Task Canceled => _canceled.Task;
        public CancellationToken Token { get; private set; }

        public void Start(CancellationToken token)
        {
            Token = token;
            token.Register(_canceled.SetResult);
            _started.SetResult();
        }
    }
}
