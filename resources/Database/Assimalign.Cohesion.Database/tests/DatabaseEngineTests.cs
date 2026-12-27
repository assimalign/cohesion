using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Tests;

/// <summary>
/// The root <see cref="DatabaseEngine"/> base (concrete-types plan §6.5, phase 3, #1259): the
/// field-backed identity, the attach semantics frozen after composition, the worker pump and the
/// state it folds (#1268), the disposal order servers, worker pumps, workers, databases, and every
/// guard of the public members.
/// </summary>
public class DatabaseEngineTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    [Fact(DisplayName = "Cohesion Test [Database] - Engine: the name and model are the constructor's, and the name is required")]
    public void Constructor_NameAndModel_ShouldBeFixed()
    {
        // Arrange / Act
        using var engine = new TestEngine("orders-engine");

        // Assert
        engine.Name.ShouldBe("orders-engine");
        engine.Model.ShouldBe(EngineModel.Sql);
        engine.State.ShouldBe(EngineState.Running);
        engine.Workers.ShouldBeEmpty();
        engine.Servers.ShouldBeEmpty();
        Should.Throw<ArgumentException>(() => new TestEngine(" "));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Engine: an attached worker is owned, listed and pumped on its own thread")]
    public async Task AttachWorker_Composing_ShouldListAndPumpTheWorker()
    {
        // Arrange
        var log = new TestLog();
        await using var engine = new TestEngine(log: log);
        var worker = new RecordingWorker(log, "test-engine/maintenance");
        var before = engine.Workers;

        // Act
        engine.Attach(worker);
        bool pumping = worker.Waiting.Wait(_timeout);

        // Assert
        pumping.ShouldBeTrue();
        engine.Workers.ShouldHaveSingleItem().ShouldBeSameAs(worker);
        before.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Engine: an attach after composition completed is refused")]
    public async Task Attach_AfterCompleteComposition_ShouldThrow()
    {
        // Arrange
        await using var engine = new TestEngine();
        var worker = new ScriptedWorker((_, _) => { });
        var server = new TestServer(engine);
        engine.Complete();
        engine.Complete();

        // Act
        var workerError = Should.Throw<InvalidOperationException>(() => engine.Attach(worker));
        var serverError = Should.Throw<InvalidOperationException>(() => engine.Attach(server));

        // Assert
        workerError.ShouldNotBeOfType<ObjectDisposedException>();
        serverError.Message.ShouldBe("Engine composition is frozen; workers and servers attach only before it completes.");
        engine.Workers.ShouldBeEmpty();
        engine.Servers.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Engine: an attach after disposal is refused as disposed")]
    public async Task Attach_AfterDispose_ShouldThrowObjectDisposed()
    {
        // Arrange
        var engine = new TestEngine();
        var server = new TestServer(engine);
        await engine.DisposeAsync();

        // Act / Assert
        Should.Throw<ObjectDisposedException>(() => engine.Attach(new ScriptedWorker((_, _) => { })));
        Should.Throw<ObjectDisposedException>(() => engine.Attach(server));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Engine: a product is attached once, worker names are unique, and a server must front its engine")]
    public async Task Attach_InvalidProducts_ShouldThrow()
    {
        // Arrange
        await using var engine = new TestEngine();
        await using var other = new TestEngine("other-engine");
        var worker = new ScriptedWorker((_, _) => { }, name: "test-engine/checkpoint");
        var server = new TestServer(engine);
        engine.Attach(worker);
        engine.Attach(server);

        // Act
        var sameWorker = Should.Throw<InvalidOperationException>(() => engine.Attach(worker));
        var sameName = Should.Throw<InvalidOperationException>(() => engine.Attach(new ScriptedWorker((_, _) => { }, name: "TEST-ENGINE/CHECKPOINT")));
        var sameServer = Should.Throw<InvalidOperationException>(() => engine.Attach(server));
        var foreign = Should.Throw<InvalidOperationException>(() => engine.Attach(new TestServer(other)));

        // Assert
        sameWorker.Message.ShouldBe("A composition product cannot be registered twice.");
        sameName.Message.ShouldBe("Worker name 'TEST-ENGINE/CHECKPOINT' is already registered.");
        sameServer.Message.ShouldBe("A composition product cannot be registered twice.");
        foreign.Message.ShouldBe("A nested server must front its owning engine.");
        Should.Throw<ArgumentNullException>(() => engine.Attach((DatabaseEngineWorker)null!));
        Should.Throw<ArgumentNullException>(() => engine.Attach((DatabaseServer)null!));
        engine.Workers.ShouldHaveSingleItem();
        engine.Servers.ShouldHaveSingleItem();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Engine: disposal disposes servers, stops every pump, disposes workers, then closes the databases")]
    public async Task DisposeAsync_Composed_ShouldDisposeInTheBaseOrder()
    {
        // Arrange
        var log = new TestLog();
        var engine = new TestEngine(log: log);
        var first = new RecordingWorker(log, "test-engine/first");
        var second = new RecordingWorker(log, "test-engine/second");
        engine.Attach(first);
        engine.Attach(second);
        engine.Attach(new TestServer(engine, log, "server-a"));
        engine.Attach(new TestServer(engine, log, "server-b"));
        engine.Complete();
        await engine.CreateDatabaseAsync("appdb");
        first.Waiting.Wait(_timeout).ShouldBeTrue();
        second.Waiting.Wait(_timeout).ShouldBeTrue();

        // Act
        await engine.DisposeAsync();
        await engine.DisposeAsync();
        engine.Dispose();

        // Assert
        var entries = log.Entries;
        entries.Take(2).ShouldBe(new[] { "server-b:stop", "server-a:stop" });
        entries.Skip(2).Take(2).ShouldBe(new[] { "test-engine/first:stopped", "test-engine/second:stopped" }, ignoreOrder: true);
        entries.Skip(4).ShouldBe(new[]
        {
            "test-engine/second:dispose",
            "test-engine/first:dispose",
            "engine:databases",
            "database:appdb:dispose",
        });
        first.Disposes.ShouldBe(1);
        engine.State.ShouldBe(EngineState.Disposed);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Engine: disposal runs every step past failures and reports them together")]
    public async Task DisposeAsync_StepsFail_ShouldRunEveryStepAndAggregate()
    {
        // Arrange
        var log = new TestLog();
        var serverFailure = new InvalidOperationException("server failed to stop");
        var workerFailure = new InvalidOperationException("worker failed to close");
        var coreFailure = new InvalidOperationException("database failed to close");
        var engine = new TestEngine(log: log) { DisposeFailure = coreFailure };
        var worker = new RecordingWorker(log, "test-engine/worker") { DisposeFailure = workerFailure };
        engine.Attach(worker);
        engine.Attach(new TestServer(engine, log) { StopFailure = serverFailure });

        // Act
        var error = await Should.ThrowAsync<AggregateException>(async () => await engine.DisposeAsync());

        // Assert
        error.InnerExceptions.ShouldBe(new Exception[] { serverFailure, workerFailure, coreFailure });
        log.Entries.ShouldContain("engine:databases");
        worker.Disposes.ShouldBe(1);
        engine.State.ShouldBe(EngineState.Disposed);
    }

    /// <summary>
    /// The worker base's release (concrete-types plan, row 7): an engine releases every worker it
    /// owns once, through the worker's release hook, after the worker's pump stopped. The worker has
    /// no public disposal; the base's protected release, which a model's builder reaches through its
    /// engine's internal re-exposure, leaves a worker an engine owns to the engine, and releases a
    /// worker no engine owns, once. The engine no longer type-tests its workers for disposal
    /// interfaces.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - Engine: a worker the engine owns is released by the engine only; one no engine owns is released once by the base's release")]
    public async Task DisposeAsync_Worker_ShouldBeReleasedOnceByItsOwner()
    {
        // Arrange
        var log = new TestLog();
        var engine = new TestEngine(log: log);
        var owned = new RecordingWorker(log, "test-engine/owned");
        var unowned = new RecordingWorker(log, "test-engine/unowned");
        engine.Attach(owned);
        engine.Complete();
        owned.Waiting.Wait(_timeout).ShouldBeTrue();

        // Act
        await TestEngine.Release(owned);
        int ownedBeforeEngine = owned.Disposes;
        await engine.DisposeAsync();
        await TestEngine.Release(owned);
        await TestEngine.Release(unowned);
        await TestEngine.Release(unowned);

        // Assert
        ownedBeforeEngine.ShouldBe(0);
        owned.Disposes.ShouldBe(1);
        unowned.Disposes.ShouldBe(1);
        var entries = log.Entries;
        Array.IndexOf(entries, "test-engine/owned:stopped").ShouldBeGreaterThanOrEqualTo(0);
        Array.IndexOf(entries, "test-engine/owned:stopped").ShouldBeLessThan(Array.IndexOf(entries, "test-engine/owned:dispose"));
        engine.Workers.ShouldNotContain(unowned);
        typeof(IAsyncDisposable).IsAssignableFrom(typeof(DatabaseEngineWorker)).ShouldBeFalse();
        typeof(IDisposable).IsAssignableFrom(typeof(DatabaseEngineWorker)).ShouldBeFalse();
    }

    /// <summary>
    /// A worker belongs to one engine (concrete-types plan, row 7): the engine claims it before it
    /// starts the worker's pump, so a worker released before the attach is refused rather than
    /// pumped with its release hook already run, and the refused worker is not released again.
    /// Before the claim moved ahead of the pump's start, the engine accepted and pumped it.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - Engine: an attach of a released worker is refused, and the worker is not pumped")]
    public async Task AttachWorker_ReleasedWorker_ShouldBeRefused()
    {
        // Arrange
        var log = new TestLog();
        await using var engine = new TestEngine(log: log);
        var worker = new RecordingWorker(log, "test-engine/released");
        await TestEngine.Release(worker);

        // Act
        var refusal = Should.Throw<InvalidOperationException>(() => engine.Attach(worker));
        await TestEngine.Release(worker);

        // Assert
        refusal.Message.ShouldContain("belongs to one engine");
        engine.Workers.ShouldBeEmpty();
        worker.Waiting.IsSet.ShouldBeFalse();
        worker.Disposes.ShouldBe(1);
    }

    /// <summary>
    /// A worker belongs to one engine (concrete-types plan, row 7): one another engine owns is
    /// refused by a second engine's attach, and neither the second engine nor the base's release
    /// releases it; its owner releases it once, at its own disposal. Before the claim, the second
    /// engine pumped it too, and the first engine's disposal released it while the second engine's
    /// pump still ran it.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - Engine: an attach of a worker another engine owns is refused, and only its owner releases it")]
    public async Task AttachWorker_WorkerAnotherEngineOwns_ShouldBeRefused()
    {
        // Arrange
        var log = new TestLog();
        var owner = new TestEngine("owner-engine", log);
        await using var other = new TestEngine("other-engine", log);
        var worker = new RecordingWorker(log, "owner-engine/shared");
        owner.Attach(worker);
        worker.Waiting.Wait(_timeout).ShouldBeTrue();

        // Act
        var refusal = Should.Throw<InvalidOperationException>(() => other.Attach(worker));
        await TestEngine.Release(worker);
        await other.DisposeAsync();
        int beforeOwner = worker.Disposes;
        await owner.DisposeAsync();

        // Assert
        refusal.Message.ShouldContain("belongs to one engine");
        other.Workers.ShouldBeEmpty();
        beforeOwner.ShouldBe(0);
        worker.Disposes.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Engine: the state is Faulted exactly while a worker holds a failure")]
    public async Task State_WorkerFailure_ShouldBeFaultedUntilTheWorkerRecovers()
    {
        // Arrange
        await using var engine = new TestEngine();
        var failing = true;
        var worker = new ScriptedWorker((self, _) =>
        {
            if (self.Begin("appdb") && failing)
            {
                self.Fail("appdb", new InvalidOperationException("checkpoint failed"), TimeSpan.Zero);
            }
        });
        engine.Attach(worker);

        // Act
        worker.RunIteration(CancellationToken.None);
        var faulted = engine.State;
        failing = false;
        worker.RunIteration(CancellationToken.None);

        // Assert
        faulted.ShouldBe(EngineState.Faulted);
        engine.State.ShouldBe(EngineState.Running);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Engine: the database members check the name, the engine and the token before the core runs")]
    public async Task DatabaseMembers_Guards_ShouldNotCallTheCore()
    {
        // Arrange
        var engine = new TestEngine();
        using var source = new CancellationTokenSource();
        source.Cancel();

        // Act / Assert: an empty name, then a canceled token.
        await Should.ThrowAsync<ArgumentException>(async () => await engine.CreateDatabaseAsync(default(DatabaseName)));
        await Should.ThrowAsync<ArgumentException>(async () => await engine.OpenDatabaseAsync(default(DatabaseName)));
        await Should.ThrowAsync<ArgumentException>(async () => await engine.DropDatabaseAsync(default(DatabaseName)));
        Should.Throw<ArgumentException>(() => engine.TryGetDatabase(default(DatabaseName), out _));
        await Should.ThrowAsync<OperationCanceledException>(async () => await engine.CreateDatabaseAsync("appdb", source.Token));
        await Should.ThrowAsync<OperationCanceledException>(async () => await engine.OpenDatabaseAsync("appdb", source.Token));
        await Should.ThrowAsync<OperationCanceledException>(async () => await engine.DropDatabaseAsync("appdb", source.Token));
        Should.Throw<OperationCanceledException>(() => engine.GetDatabasesAsync(source.Token));
        engine.CoreCalls.ShouldBe(0);

        // Act / Assert: a disposed engine.
        await engine.DisposeAsync();
        await Should.ThrowAsync<ObjectDisposedException>(async () => await engine.CreateDatabaseAsync("appdb"));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await engine.OpenDatabaseAsync("appdb"));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await engine.DropDatabaseAsync("appdb"));
        Should.Throw<ObjectDisposedException>(() => engine.TryGetDatabase("appdb", out _));
        Should.Throw<ObjectDisposedException>(() => engine.GetDatabasesAsync());
        engine.CoreCalls.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Engine: the database members forward to the cores")]
    public async Task DatabaseMembers_Valid_ShouldForwardToTheCores()
    {
        // Arrange
        await using var engine = new TestEngine();

        // Act
        var created = await engine.CreateDatabaseAsync("appdb");
        await engine.CreateDatabaseAsync("audit");
        var opened = await engine.OpenDatabaseAsync("APPDB");
        bool found = engine.TryGetDatabase("appdb", out var fetched);
        var listed = new List<DatabaseInstance>();
        await foreach (var database in engine.GetDatabasesAsync())
        {
            listed.Add(database);
        }

        await engine.DropDatabaseAsync("audit");
        bool dropped = !engine.TryGetDatabase("audit", out _);

        // Assert
        opened.ShouldBeSameAs(created);
        found.ShouldBeTrue();
        fetched.ShouldBeSameAs(created);
        listed.Select(database => (string)database.Name).ShouldBe(new[] { "appdb", "audit" });
        dropped.ShouldBeTrue();
        created.Engine.ShouldBeSameAs(engine);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Engine: the offline list is the leaf's")]
    public async Task OfflineDatabases_LeafComputed_ShouldBeTheLeafsList()
    {
        // Arrange
        await using var engine = new TestEngine { Offline = [new DatabaseName("appdb")] };

        // Act / Assert
        engine.OfflineDatabases.ShouldHaveSingleItem().ShouldBe(new DatabaseName("appdb"));
    }

    /// <summary>
    /// A holder closes a database outside the engine: once the close ended the leaf no longer
    /// tracks it, the lookup does not find it, and an open opens the database again as a new
    /// instance (owner decision 33, #1289).
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - Engine: a database a holder closed is forgotten and reopened by the next open")]
    public async Task OpenDatabaseAsync_DatabaseAHolderClosed_ShouldReopenIt()
    {
        // Arrange
        await using var engine = new TestEngine();
        var database = await engine.CreateDatabaseAsync("appdb");

        // Act
        await database.DisposeAsync();
        bool trackedAfterTheClose = engine.Tracks(database);
        bool found = engine.TryGetDatabase("appdb", out _);
        var reopened = await engine.OpenDatabaseAsync("appdb");

        // Assert
        engine.Forgets.ShouldBe(1);
        trackedAfterTheClose.ShouldBeFalse();
        found.ShouldBeFalse();
        reopened.ShouldNotBeSameAs(database);
        engine.Reopens.ShouldBe(1);
        engine.Tracks(reopened).ShouldBeTrue();
        engine.TryGetDatabase("appdb", out var fetched).ShouldBeTrue();
        fetched.ShouldBeSameAs(reopened);
    }

    /// <summary>
    /// An open that finds the database while a holder's close still runs waits for the close to
    /// end and opens the database again; it never hands out the closing instance. Meanwhile the
    /// lookup does not report the closing database.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - Engine: an open during a holder's close waits for it, then reopens")]
    public async Task OpenDatabaseAsync_WhileAHolderClosesTheDatabase_ShouldWaitForTheCloseThenReopen()
    {
        // Arrange: every close holds at the gate.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = new TestEngine { CloseGate = gate };
        using var released = new Release(() => gate.TrySetResult());
        var database = (TestDatabase)await engine.CreateDatabaseAsync("appdb");
        var close = database.DisposeAsync().AsTask();
        await database.Closing.WaitAsync(_timeout);

        // Act: the lookup of a closing database needs no other thread, so when the call returns, the
        // open waits for the close or has ended (#2273).
        var open = engine.OpenDatabaseAsync("appdb").AsTask();
        bool openWaited = !open.IsCompleted;
        bool foundWhileClosing = engine.TryGetDatabase("appdb", out _);
        bool trackedWhileClosing = engine.Tracks(database);
        gate.SetResult();
        await close.WaitAsync(_timeout);
        var reopened = await open.WaitAsync(_timeout);

        // Assert
        foundWhileClosing.ShouldBeFalse();
        openWaited.ShouldBeTrue();
        trackedWhileClosing.ShouldBeTrue();
        reopened.ShouldNotBeSameAs(database);
        engine.Forgets.ShouldBe(1);
        engine.Reopens.ShouldBe(1);
        engine.Tracks(database).ShouldBeFalse();
    }

    /// <summary>
    /// An open waiting for a holder's close observes its token: canceled, it throws and leaves the
    /// close to end on its own, after which the database is forgotten as usual.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - Engine: an open waiting for a close observes its token")]
    public async Task OpenDatabaseAsync_CanceledWhileWaitingForAClose_ShouldThrowAndLeaveTheClose()
    {
        // Arrange
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = new TestEngine { CloseGate = gate };
        using var released = new Release(() => gate.TrySetResult());
        var database = (TestDatabase)await engine.CreateDatabaseAsync("appdb");
        var close = database.DisposeAsync().AsTask();
        await database.Closing.WaitAsync(_timeout);
        using var source = new CancellationTokenSource();

        // Act
        var open = engine.OpenDatabaseAsync("appdb", source.Token).AsTask();
        source.CancelAfter(TimeSpan.FromMilliseconds(50));
        var canceled = await Should.ThrowAsync<OperationCanceledException>(async () => await open.WaitAsync(_timeout));
        gate.SetResult();
        await close.WaitAsync(_timeout);

        // Assert
        canceled.CancellationToken.ShouldBe(source.Token);
        engine.Forgets.ShouldBe(1);
        engine.Tracks(database).ShouldBeFalse();
        engine.Reopens.ShouldBe(0);
    }

    /// <summary>
    /// The leaf drops a database a holder is closing: its own disposal of the database waits for
    /// the holder's close, which does not wait for the leaf's lock, because the leaf let the
    /// database go first. Nothing deadlocks, and the database is closed once.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - Engine: a drop during a holder's close waits for it without deadlocking")]
    public async Task DropDatabaseAsync_WhileAHolderClosesTheDatabase_ShouldWaitForTheClose()
    {
        // Arrange
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = new TestEngine { CloseGate = gate };
        using var released = new Release(() => gate.TrySetResult());
        var database = (TestDatabase)await engine.CreateDatabaseAsync("appdb");
        var close = database.DisposeAsync().AsTask();
        await database.Closing.WaitAsync(_timeout);

        // Act: the leaf's drop core waits for the close, so it runs off the test's thread. The check
        // waits until the drop has reached the core and its thread blocks, or until it ends (#2273).
        int calls = engine.CoreCalls;
        Thread? dropThread = null;
        var drop = DedicatedTestTask.Run(async () =>
        {
            Volatile.Write(ref dropThread, Thread.CurrentThread);
            await engine.DropDatabaseAsync("appdb");
        });
        bool dropWaited = !await EndsOrBlocks(drop, () => Volatile.Read(ref dropThread), () => engine.CoreCalls > calls);
        gate.SetResult();
        await drop.WaitAsync(_timeout);
        await close.WaitAsync(_timeout);

        // Assert
        dropWaited.ShouldBeTrue();
        database.AsyncDisposeCores.ShouldBe(1);
        database.DisposeCores.ShouldBe(0);
        engine.Forgets.ShouldBe(1);
        await Should.ThrowAsync<DatabaseNotFoundException>(async () => await engine.OpenDatabaseAsync("appdb"));
    }

    /// <summary>
    /// The engine's disposal closes its databases after a holder's close of one of them ended:
    /// committed work is durable when the engine's disposal completes, whoever closed it.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - Engine: disposal waits for a holder's close it finds running")]
    public async Task DisposeAsync_WhileAHolderClosesADatabase_ShouldWaitForThatClose()
    {
        // Arrange
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new TestEngine { CloseGate = gate };
        var database = (TestDatabase)await engine.CreateDatabaseAsync("appdb");
        var close = database.DisposeAsync().AsTask();
        await database.Closing.WaitAsync(_timeout);

        // Act: nothing before the databases makes this disposal wait, so when the call returns, it
        // waits for the close or has ended (#2273).
        var disposal = engine.DisposeAsync().AsTask();
        bool disposalWaited = !disposal.IsCompleted;
        gate.SetResult();
        await disposal.WaitAsync(_timeout);
        await close.WaitAsync(_timeout);

        // Assert
        disposalWaited.ShouldBeTrue();
        database.AsyncDisposeCores.ShouldBe(1);
        engine.State.ShouldBe(EngineState.Disposed);
    }

    /// <summary>
    /// An open that replaces an offline instance lets it go before it closes it. A second caller that
    /// looks the database up in that moment waits for the new instance: the old one is no longer
    /// known as offline, and handing it out would give the caller a database that closes.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - Engine: an open never hands out the offline instance that another open replaces")]
    public async Task OpenDatabaseAsync_WhileAnotherOpenReplacesTheOfflineInstance_ShouldReturnTheNewOne()
    {
        // Arrange: the second caller stops between its two lookups until the first one's open has
        // let the offline instance go.
        await using var engine = new TestEngine();
        var offline = await engine.CreateDatabaseAsync("appdb");
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var letGo = new ManualResetEventSlim();
        using var closes = new ManualResetEventSlim();
        using var released = new Release(() => { letGo.Set(); closes.Set(); });
        var isSecond = new AsyncLocal<bool>();
        int lookups = 0;
        bool looksAgain = false;
        engine.OfflineError = _ => engine.Tracks(offline) ? CreateOfflineError("offline", StorageOfflineCause.CheckpointFailures, new IOException("disk")) : null;
        engine.BeforeLookup = () =>
        {
            if (isSecond.Value && ++lookups == 2)
            {
                looked.SetResult();
                letGo.Wait(_timeout);
                Volatile.Write(ref looksAgain, true);
            }
        };
        engine.OpenOperation = (name, _) =>
        {
            engine.LetGo(offline);
            letGo.Set();
            closes.Wait(_timeout);
            offline.Dispose();
            return new ValueTask<DatabaseInstance>(engine.OpenCoreDirectly(name));
        };

        // Act: the offline instance closes only once the second caller has looked it up and waits,
        // which is when its thread blocks (#2273).
        Thread? secondThread = null;
        var second = DedicatedTestTask.Run(async () =>
        {
            isSecond.Value = true;
            Volatile.Write(ref secondThread, Thread.CurrentThread);
            return await engine.OpenDatabaseAsync("appdb");
        });
        await looked.Task.WaitAsync(_timeout);
        var first = engine.OpenDatabaseAsync("appdb").AsTask();
        bool secondWaited = !await EndsOrBlocks(second, () => Volatile.Read(ref secondThread), () => Volatile.Read(ref looksAgain));
        closes.Set();
        var replacement = await first.WaitAsync(_timeout);

        // Assert
        secondWaited.ShouldBeTrue();
        (await second.WaitAsync(_timeout)).ShouldBeSameAs(replacement);
        replacement.ShouldNotBeSameAs(offline);
        engine.Reopens.ShouldBe(1);
    }

    /// <summary>
    /// A holder closes the database after an open has made it and before that open has ended. A caller
    /// that waited for the close joins the open and gets the closed instance once more. That is no
    /// defect of the leaf, which forgot it: the caller opens the database again.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - Engine: a database closed before its open ended is opened again")]
    public async Task OpenDatabaseAsync_ClosedBeforeItsOpenEnded_ShouldOpenItAgain()
    {
        // Arrange
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var made = new TaskCompletionSource<DatabaseInstance>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = new TestEngine { CloseGate = gate };
        using var released = new Release(() => { gate.TrySetResult(); end.TrySetResult(); });
        engine.OpenOperation = async (name, _) =>
        {
            engine.OpenOperation = null;
            var database = await engine.CreateCoreDirectly(name);
            made.SetResult(database);
            await end.Task;
            return database;
        };
        var first = engine.OpenDatabaseAsync("appdb").AsTask();
        var closed = await made.Task.WaitAsync(_timeout);
        var close = closed.DisposeAsync().AsTask();
        var second = engine.OpenDatabaseAsync("appdb").AsTask();

        // Act
        gate.SetResult();
        await close.WaitAsync(_timeout);
        bool secondWaited = !await CompletesWithin(second, TimeSpan.FromMilliseconds(200));
        end.SetResult();
        var opened = await first.WaitAsync(_timeout);

        // Assert
        secondWaited.ShouldBeTrue();
        opened.ShouldNotBeSameAs(closed);
        opened.IsClosing.ShouldBeFalse();
        (await second.WaitAsync(_timeout)).ShouldBeSameAs(opened);
        engine.FailedOpens.ShouldBeEmpty();
    }

    /// <summary>
    /// A leaf that keeps tracking a closed database would hand the closed instance back forever;
    /// the open reports the defect instead of spinning.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database] - Engine: an open refuses a closed instance the leaf never forgot")]
    public async Task OpenDatabaseAsync_LeafKeepsAClosedDatabase_ShouldRefuseRatherThanSpin()
    {
        // Arrange
        await using var engine = new TestEngine { KeepClosedDatabases = true };
        var database = await engine.CreateDatabaseAsync("appdb");
        await database.DisposeAsync();

        // Act
        var error = await Should.ThrowAsync<InvalidOperationException>(async () => await engine.OpenDatabaseAsync("appdb").AsTask().WaitAsync(_timeout));

        // Assert
        error.Message.ShouldBe("Engine 'test-engine' still tracks database 'appdb' after its close ended; the engine did not forget it.");
        engine.Forgets.ShouldBe(1);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern StorageOfflineException CreateOfflineError(string message, StorageOfflineCause cause, Exception failure);

    private static async Task<bool> CompletesWithin(Task task, TimeSpan wait)
        => await Task.WhenAny(task, Task.Delay(wait)) == task;

    // Waits until a call that another thread runs ends, or until it has reached the point that the
    // condition names and its thread blocks, which is the call waiting. Returns whether it ended.
    private static async Task<bool> EndsOrBlocks(Task call, Func<Thread?> thread, Func<bool> reached)
    {
        using var timeout = new CancellationTokenSource(_timeout);
        while (!call.IsCompleted && !(reached() && thread() is { } running && (running.ThreadState & ThreadState.WaitSleepJoin) != 0))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1), timeout.Token);
        }

        return call.IsCompleted;
    }

    // Lets a held close end when a test leaves its scope, a failed assertion included. Declared
    // after the engine, it runs before the engine's disposal, which waits for that close.
    private sealed class Release : IDisposable
    {
        private readonly Action _release;

        public Release(Action release)
        {
            _release = release;
        }

        public void Dispose() => _release();
    }
}
