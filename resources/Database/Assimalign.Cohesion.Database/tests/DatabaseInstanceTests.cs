using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Tests;

/// <summary>
/// The root <see cref="DatabaseInstance"/> base (concrete-types plan rows 1 and 8, phase 3, #1259):
/// the field-backed name and engine, the session factory's guards, and idempotent disposal. The
/// base has no capability member (owner decision 50 of 2026-10-09).
/// </summary>
public class DatabaseInstanceTests
{
    [Fact(DisplayName = "Cohesion Test [Database] - Database: the name and engine are the constructor's, and both are required")]
    public void Constructor_Identity_ShouldBeFixedAndChecked()
    {
        // Arrange
        var engine = new TestEngine();

        // Act
        var database = new TestDatabase("appdb", engine);

        // Assert
        database.Name.ShouldBe(new DatabaseName("appdb"));
        database.Engine.ShouldBeSameAs(engine);
        var empty = Should.Throw<ArgumentException>(() => new TestDatabase(default, engine));
        empty.Message.ShouldBe(Should.Throw<ArgumentException>(() => engine.HasFailingWorker(default)).Message);
        empty.Message.ShouldContain("The name is empty.", Case.Sensitive);
        Should.Throw<ArgumentNullException>(() => new TestDatabase("appdb", null!));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Database: a session is created by the core while the database is open and the token is not canceled")]
    public async Task CreateSessionAsync_Guards_ShouldCheckBeforeTheCore()
    {
        // Arrange
        var database = new TestDatabase("appdb", new TestEngine());
        using var source = new CancellationTokenSource();
        source.Cancel();

        // Act
        var session = await database.CreateSessionAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () => await database.CreateSessionAsync(source.Token));
        database.Dispose();
        await Should.ThrowAsync<ObjectDisposedException>(async () => await database.CreateSessionAsync());

        // Assert
        session.Database.ShouldBeSameAs(database);
        database.Sessions.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Database: disposal is idempotent across both disposal members")]
    public async Task Dispose_Repeated_ShouldReachTheLeafOnce()
    {
        // Arrange
        var engine = new TestEngine();
        var synchronous = new TestDatabase("first", engine);
        var asynchronous = new TestDatabase("second", engine);

        // Act
        synchronous.Dispose();
        synchronous.Dispose();
        await synchronous.DisposeAsync();
        await asynchronous.DisposeAsync();
        await asynchronous.DisposeAsync();
        asynchronous.Dispose();

        // Assert
        synchronous.DisposeCores.ShouldBe(1);
        synchronous.AsyncDisposeCores.ShouldBe(0);
        asynchronous.AsyncDisposeCores.ShouldBe(1);
        asynchronous.DisposeCores.ShouldBe(0);
        synchronous.Disposed.ShouldBeTrue();
    }

    /// <summary>
    /// A disposal call made while another caller's close runs waits for that close to end, both
    /// the asynchronous one and the blocking one, so the engine never reuses a database's files
    /// ahead of a close a holder started (owner decision 33, #1289).
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - Database: a disposal call made during another caller's close waits for it")]
    public async Task Dispose_WhileAnotherCallerCloses_ShouldWaitForThatClose()
    {
        // Arrange
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new TestEngine();
        var database = new TestDatabase("appdb", engine, closeGate: gate);
        var first = database.DisposeAsync().AsTask();
        await database.Closing.WaitAsync(_timeout);

        // Act: the checks read state rather than wait a fixed time (#2273). The asynchronous call
        // returns at once, with the close's task or a completed one; the blocking call is waited
        // for until it ends or its thread blocks, which is the call waiting for the close.
        var second = database.DisposeAsync().AsTask();
        bool secondWaited = !second.IsCompleted;
        Thread? blockingThread = null;
        var blocking = DedicatedTestTask.Run(() =>
        {
            Volatile.Write(ref blockingThread, Thread.CurrentThread);
            database.Dispose();
        });
        bool blockingWaited = !await EndsOrBlocks(blocking, () => Volatile.Read(ref blockingThread));
        gate.SetResult();
        await Task.WhenAll(first, second, blocking).WaitAsync(_timeout);

        // Assert
        secondWaited.ShouldBeTrue();
        blockingWaited.ShouldBeTrue();
        database.AsyncDisposeCores.ShouldBe(1);
        database.DisposeCores.ShouldBe(0);
        engine.Forgets.ShouldBe(1);
    }

    /// <summary>
    /// The first close hands the database to its engine once its core ended, whichever disposal
    /// member ran it and whatever the core threw, and only once.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - Database: a close tells its engine once, after the core, even when the core throws")]
    public async Task Dispose_CloseEnded_ShouldTellTheEngineOnce()
    {
        // Arrange
        var engine = new TestEngine();
        var synchronous = new TestDatabase("first", engine);
        var failing = new FailingTestDatabase("second", engine);

        // Act
        synchronous.Dispose();
        await synchronous.DisposeAsync();
        int afterTheFirst = engine.Forgets;
        await Should.ThrowAsync<InvalidOperationException>(async () => await failing.DisposeAsync());
        await failing.DisposeAsync();

        // Assert
        afterTheFirst.ShouldBe(1);
        engine.Forgets.ShouldBe(2);
    }

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    // Waits until a call another thread runs ends or its thread blocks, which is the call
    // waiting; returns whether it ended.
    private static async Task<bool> EndsOrBlocks(Task call, Func<Thread?> thread)
    {
        using var timeout = new CancellationTokenSource(_timeout);
        while (!call.IsCompleted && !(thread() is { } running && (running.ThreadState & ThreadState.WaitSleepJoin) != 0))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1), timeout.Token);
        }

        return call.IsCompleted;
    }

    // A database whose close fails, for the close's notification to its engine.
    private sealed class FailingTestDatabase : DatabaseInstance
    {
        public FailingTestDatabase(DatabaseName name, DatabaseEngine engine)
            : base(name, engine)
        {
        }

        protected override ValueTask<DatabaseSession> CreateSessionCoreAsync(CancellationToken cancellationToken)
            => new(new TestSession(this));

        protected override void DisposeCore() => throw new InvalidOperationException("The close failed.");

        protected override ValueTask DisposeAsyncCore() => throw new InvalidOperationException("The close failed.");
    }
}
