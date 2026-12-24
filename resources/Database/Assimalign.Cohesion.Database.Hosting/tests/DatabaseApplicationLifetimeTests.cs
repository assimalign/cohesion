using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

/// <summary>
/// Verifies nested endpoint lifecycle and complete host-run integration.
/// </summary>
public sealed class DatabaseApplicationLifetimeTests
{
    /// <summary>
    /// Verifies a listenerless application's run waits for a shutdown request.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Run: listenerless application waits for shutdown")]
    public async Task Run_WithoutServers_ShouldWaitForShutdown()
    {
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine("recording-engine", _ => new RecordingEngine());
        await using var application = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Task running = application.RunAsync(timeout.Token);
        while (application.Context.State != HostState.Started)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        running.IsCompleted.ShouldBeFalse();
        application.Context.Servers.ShouldBeEmpty();
        application.Context.Shutdown();
        await running;
        application.Context.State.ShouldBe(HostState.Stopped);
    }

    /// <summary>
    /// Verifies engines remain usable after stop but endpoints cannot be restarted.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Lifecycle: nested servers run once and restart is rejected")]
    public async Task Start_AfterStop_ShouldRejectRestartWithoutRestartingServers()
    {
        var log = new List<string>();
        var engine = new RecordingEngine();
        engine.AddServer(owner => new RecordingServer(log, "nested", owner));
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine.Name, _ => engine);
        await using var application = builder.Build();

        await ((IHost)application).StartAsync(DatabaseHostTestHarness.Timeout());
        await ((IHost)application).StopAsync(DatabaseHostTestHarness.Timeout());
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await ((IHost)application).StartAsync(DatabaseHostTestHarness.Timeout()));

        engine.State.ShouldBe(EngineState.Running);
        log.ShouldBe(["nested:start", "nested:stop"]);
    }

    /// <summary>
    /// Verifies failed startup rolls back prior services and consumes the start lifecycle.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Lifecycle: nested startup failure rolls back and prevents retry")]
    public async Task Start_WhenNestedServerFails_ShouldRollbackAndRejectRetry()
    {
        var log = new List<string>();
        var failure = new InvalidOperationException("listener failed");
        var engine = new RecordingEngine();
        engine.AddServer(owner => new RecordingServer(log, "first", owner));
        engine.AddServer(owner => new RecordingServer(log, "failing", owner) { StartException = failure });
        var builder = DatabaseApplication.CreateBuilder();
        builder.Services.AddSingleton<IHostService>(new RecordingService(log, "service"));
        builder.AddEngine(engine.Name, _ => engine);
        await using var application = builder.Build();

        var actual = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await ((IHost)application).StartAsync(DatabaseHostTestHarness.Timeout()));

        // The host rolls back every service it started, the failed server included, but a failed
        // start is terminal on the server base: the failing server released what its start held,
        // so its stop reaches no core (concrete-types plan, phase 6).
        actual.ShouldBeSameAs(failure);
        log.ShouldBe(["service:start", "first:start", "failing:start", "first:stop", "service:stop"]);
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await ((IHost)application).StartAsync(DatabaseHostTestHarness.Timeout()));
    }

    /// <summary>
    /// Verifies stop errors do not prevent cleanup of independent owned roots.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Dispose: stop failure still disposes all owned engines")]
    public async Task Dispose_WhenServerStopFails_ShouldDisposeIndependentOwnedEngines()
    {
        var first = new RecordingEngine("first");
        var second = new RecordingEngine("second");
        var server = new RecordingServer([], engine: first)
        {
            StopException = new InvalidOperationException("stop failed"),
        };
        first.AddServer(_ => server);
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(first.Name, _ => first);
        builder.AddEngine(second.Name, _ => second);
        var application = builder.Build();
        await ((IHost)application).StartAsync(DatabaseHostTestHarness.Timeout());

        await Should.ThrowAsync<AggregateException>(async () => await ((IAsyncDisposable)application).DisposeAsync());

        // The host's stop ran the server's stop core, which failed; the engine's disposal of the
        // stopped server then finds nothing left to stop.
        first.DisposeCount.ShouldBe(1);
        second.DisposeCount.ShouldBe(1);
        server.Stops.ShouldBe(1);
    }

    /// <summary>
    /// Checks that a starting service can still use its engine while disposal cancels startup.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Concurrent disposal waits for a starting service")]
    public async Task DisposeAsync_ConcurrentStart_ShouldKeepEngineUntilRollback()
    {
        // Arrange
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new RecordingEngine();
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine.Name, _ => engine);
        builder.Services.AddSingleton<IHostService>(new DelegateHostService(_ => release.Task, _ => Task.CompletedTask));
        IHost host = builder.Build();
        Task start = host.StartAsync(CancellationToken.None);

        // Act
        Task dispose = host.DisposeAsync().AsTask();
        EngineState duringStart = engine.State;
        release.SetResult();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        duringStart.ShouldBe(EngineState.Running);
        await Should.ThrowAsync<OperationCanceledException>(() => start);
        engine.State.ShouldBe(EngineState.Disposed);
        engine.DisposeCount.ShouldBe(1);
    }

    /// <summary>
    /// Checks that an independent stop drains services before disposal closes the engine.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Concurrent disposal waits for a stopping service")]
    public async Task DisposeAsync_ConcurrentStop_ShouldKeepEngineUntilDrained()
    {
        // Arrange
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new RecordingEngine();
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine.Name, _ => engine);
        builder.Services.AddSingleton<IHostService>(new DelegateHostService(_ => Task.CompletedTask, _ => release.Task));
        IHost host = builder.Build();
        await host.StartAsync(CancellationToken.None);
        Task stop = host.StopAsync(CancellationToken.None);

        // Act
        Task dispose = host.DisposeAsync().AsTask();
        EngineState duringStop = engine.State;
        release.SetResult();
        await Task.WhenAll(stop, dispose).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        duringStop.ShouldBe(EngineState.Running);
        engine.State.ShouldBe(EngineState.Disposed);
        engine.DisposeCount.ShouldBe(1);
    }

    /// <summary>
    /// Two callers race the application's one permitted start. Both calls must succeed.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Concurrent starts enter the application lifecycle once")]
    public async Task StartAsync_ConcurrentCallers_ShouldStartAndStopOneServiceOnce()
    {
        for (int round = 0; round < 64; round++)
        {
            // Arrange
            int starts = 0, stops = 0;
            using var ready = new CountdownEvent(2);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            bool go = false;
            var builder = DatabaseApplication.CreateBuilder();
            builder.AddEngine("recording-engine", _ => new RecordingEngine());
            builder.Services.AddSingleton<IHostService>(new DelegateHostService(
                _ => { Interlocked.Increment(ref starts); return Task.CompletedTask; },
                _ => { Interlocked.Increment(ref stops); return Task.CompletedTask; }));
            await using IHost host = builder.Build();

            // Act
            Task first = DedicatedTestTask.Run(StartAsync);
            Task second = DedicatedTestTask.Run(StartAsync);
            ready.Wait(timeout.Token);
            Volatile.Write(ref go, true);
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
            await host.StopAsync(CancellationToken.None);

            // Assert
            starts.ShouldBe(1);
            stops.ShouldBe(1);
            host.Context.State.ShouldBe(HostState.Stopped);

            Task StartAsync()
            {
                ready.Signal();
                while (!Volatile.Read(ref go))
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    Thread.SpinWait(1);
                }
                return host.StartAsync(timeout.Token);
            }
        }
    }
}
