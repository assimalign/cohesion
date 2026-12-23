using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Hosting.Tests;

public sealed class HostConcurrencyTests
{
    private const string displayPrefix = "Cohesion Test [Hosting] - Concurrent host calls: ";
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(5);

    [Fact(DisplayName = displayPrefix + "Dispose cancels startup and waits for rollback")]
    public async Task DisposeAsync_DuringStart_ShouldCancelAndRollBackOnce()
    {
        // Arrange
        var release = Gate();
        int firstStops = 0, secondStops = 0;
        CancellationToken startup = default;
        IHost host = new TestHost(new TestHostOptions
        {
            HostedServices =
            {
                new DelegateHostService(_ => Task.CompletedTask, _ =>
                {
                    firstStops++;
                    return Task.CompletedTask;
                }),
                new DelegateHostService(token =>
                {
                    startup = token;
                    return release.Task;
                }, _ =>
                {
                    secondStops++;
                    return Task.CompletedTask;
                }),
            },
        });
        Task start = host.StartAsync(CancellationToken.None);

        // Act
        Task dispose = host.DisposeAsync().AsTask();
        bool cancelled = startup.IsCancellationRequested;
        bool waiting = !dispose.IsCompleted;
        release.SetResult();
        await dispose.WaitAsync(_timeout);

        // Assert
        cancelled.ShouldBeTrue();
        waiting.ShouldBeTrue();
        await Should.ThrowAsync<OperationCanceledException>(() => start);
        firstStops.ShouldBe(1);
        secondStops.ShouldBe(1);
        host.Context.State.ShouldBe(HostState.Failed);
        await Should.ThrowAsync<ObjectDisposedException>(() => host.StartAsync(CancellationToken.None));
    }

    [Fact(DisplayName = displayPrefix + "Dispose waits for OnStarted before stopping")]
    public async Task DisposeAsync_DuringStartedHook_ShouldWaitThenStop()
    {
        // Arrange
        var entered = Gate();
        using var release = new ManualResetEventSlim();
        int stops = 0;
        IHost host = new HookRecordingHost(new TestHostOptions(), phase =>
        {
            if (phase == "OnStarted")
            {
                entered.SetResult();
                release.Wait(_timeout).ShouldBeTrue();
            }
            if (phase == "OnStopped")
            {
                Interlocked.Increment(ref stops);
            }
        });
        Task start = Task.Run(() => host.StartAsync(CancellationToken.None));
        await entered.Task.WaitAsync(_timeout);

        // Act
        Task dispose = host.DisposeAsync().AsTask();
        bool waiting = !dispose.IsCompleted && Volatile.Read(ref stops) == 0;
        release.Set();
        await Task.WhenAll(start, dispose).WaitAsync(_timeout);

        // Assert
        waiting.ShouldBeTrue();
        stops.ShouldBe(1);
        host.Context.State.ShouldBe(HostState.Stopped);
    }

    [Fact(DisplayName = displayPrefix + "A throwing shutdown callback cannot cut disposal short")]
    public async Task DisposeAsync_ThrowingCancellationCallback_ShouldFinishRollback()
    {
        // Arrange
        var release = Gate();
        bool invoked = false;
        IHost host = new TestHost(new TestHostOptions
        {
            HostedServices =
            {
                new DelegateHostService(async token =>
                {
                    using var registration = token.Register(() =>
                    {
                        invoked = true;
                        throw new InvalidOperationException("callback");
                    });
                    await release.Task;
                }),
            },
        });
        Task start = host.StartAsync(CancellationToken.None);

        // Act
        Task dispose = host.DisposeAsync().AsTask();
        bool waiting = !dispose.IsCompleted;
        release.SetResult();
        await dispose.WaitAsync(_timeout);

        // Assert
        invoked.ShouldBeTrue();
        waiting.ShouldBeTrue();
        await Should.ThrowAsync<OperationCanceledException>(() => start);
        host.Context.State.ShouldBe(HostState.Failed);
    }

    [Fact(DisplayName = displayPrefix + "Both disposals wait for the same start")]
    public async Task DisposeAsync_TwiceDuringStart_ShouldWaitForBothCallers()
    {
        // Arrange
        var release = Gate();
        IHost host = new TestHost(new TestHostOptions
        {
            HostedServices = { new DelegateHostService(_ => release.Task) },
        });
        Task start = host.StartAsync(CancellationToken.None);

        // Act
        Task first = host.DisposeAsync().AsTask();
        Task second = host.DisposeAsync().AsTask();
        bool bothWaiting = !first.IsCompleted && !second.IsCompleted;
        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(_timeout);

        // Assert
        bothWaiting.ShouldBeTrue();
        await Should.ThrowAsync<OperationCanceledException>(() => start);
        await Should.ThrowAsync<ObjectDisposedException>(() => host.StopAsync(CancellationToken.None));
    }

    [Fact(DisplayName = displayPrefix + "Dispose waits for failure reporting after rollback")]
    public async Task DisposeAsync_DuringFailureReport_ShouldWaitForReport()
    {
        // Arrange
        var reporting = Gate();
        var release = Gate();
        var failure = new InvalidOperationException("start");
        IHost host = new HookRecordingHost(new TestHostOptions
        {
            HostedServices = { new DelegateHostService(_ => throw failure) },
        }, _ => { }, (_, _) =>
        {
            reporting.SetResult();
            return release.Task;
        });
        Task start = host.StartAsync(CancellationToken.None);
        await reporting.Task.WaitAsync(_timeout);

        // Act
        Task dispose = host.DisposeAsync().AsTask();
        bool waiting = !dispose.IsCompleted;
        release.SetResult();
        await dispose.WaitAsync(_timeout);

        // Assert
        waiting.ShouldBeTrue();
        (await Should.ThrowAsync<InvalidOperationException>(() => start)).ShouldBeSameAs(failure);
    }

    [Fact(DisplayName = displayPrefix + "A late report cannot replace a retry's diagnostics")]
    public async Task StartAsync_DuringFailureReport_ShouldKeepTheRetryIndependent()
    {
        // Arrange
        var reporting = Gate();
        var release = Gate();
        var failure = new InvalidOperationException("first start");
        var reportFailure = new InvalidOperationException("first report");
        int attempts = 0;
        var host = new HookRecordingHost(new TestHostOptions
        {
            HostedServices =
            {
                new DelegateHostService(_ => ++attempts == 1 ? throw failure : Task.CompletedTask),
            },
        }, _ => { }, (_, _) =>
        {
            reporting.SetResult();
            return release.Task;
        });
        await using IHost lifetime = host;
        Task first = lifetime.StartAsync(CancellationToken.None);
        await reporting.Task.WaitAsync(_timeout);

        // Act
        await lifetime.StartAsync(CancellationToken.None);
        release.SetException(reportFailure);
        var actual = await Should.ThrowAsync<InvalidOperationException>(() => first);

        // Assert
        actual.ShouldBeSameAs(failure);
        actual.Data["Assimalign.Cohesion.Hosting.StartFailureHookException"].ShouldBeSameAs(reportFailure);
        host.StartFailureHookException.ShouldBeNull();
        host.Context.State.ShouldBe(HostState.Started);
    }

    [Fact(DisplayName = displayPrefix + "Disposal drains services even when the stopping hook throws")]
    public async Task DisposeAsync_StoppingHookFails_ShouldDrainAndAllowAnotherDisposal()
    {
        // Arrange
        var failure = new InvalidOperationException("stopping");
        int stops = 0;
        IHost host = new HookRecordingHost(new TestHostOptions
        {
            HostedServices =
            {
                new DelegateHostService(_ => Task.CompletedTask, _ =>
                {
                    stops++;
                    return Task.CompletedTask;
                }),
            },
        }, phase =>
        {
            if (phase == "OnStopping") { throw failure; }
        });
        await host.StartAsync(CancellationToken.None);

        // Act
        var actual = await Should.ThrowAsync<InvalidOperationException>(() => host.DisposeAsync().AsTask());
        await host.DisposeAsync();

        // Assert
        actual.ShouldBeSameAs(failure);
        stops.ShouldBe(1);
        host.Context.State.ShouldBe(HostState.Stopped);
    }

    [Fact(DisplayName = displayPrefix + "Dispose joins a stop in progress")]
    public async Task DisposeAsync_DuringStop_ShouldWaitForStop()
    {
        // Arrange
        var release = Gate();
        IHost host = WithStop(_ => release.Task);
        await host.StartAsync(CancellationToken.None);
        Task stop = host.StopAsync(CancellationToken.None);

        // Act
        Task dispose = host.DisposeAsync().AsTask();
        bool waiting = !dispose.IsCompleted;
        release.SetResult();
        await Task.WhenAll(stop, dispose).WaitAsync(_timeout);

        // Assert
        waiting.ShouldBeTrue();
        host.Context.State.ShouldBe(HostState.Stopped);
    }

    [Fact(DisplayName = displayPrefix + "Only the caller that began the stop sees its failure")]
    public async Task DisposeAsync_DuringFailingStop_ShouldWaitWithoutTakingTheFailure()
    {
        // Arrange
        var release = Gate();
        var failure = new InvalidOperationException("stop");
        IHost host = WithStop(_ => release.Task);
        await host.StartAsync(CancellationToken.None);
        Task stop = host.StopAsync(CancellationToken.None);

        // Act
        Task dispose = host.DisposeAsync().AsTask();
        bool waiting = !dispose.IsCompleted;
        release.SetException(failure);
        await dispose.WaitAsync(_timeout);

        // Assert
        waiting.ShouldBeTrue();
        (await Should.ThrowAsync<InvalidOperationException>(() => stop)).ShouldBeSameAs(failure);
    }

    [Fact(DisplayName = displayPrefix + "Overlapping starts admit each service once")]
    public async Task StartAsync_TwoCallers_ShouldStartEveryServiceOnce()
    {
        // Arrange
        var entered = Gate();
        using var release = new ManualResetEventSlim();
        int first = 0, second = 0, reads = 0;
        var host = new TestHost(new TestHostOptions
        {
            HostedServices =
            {
                new DelegateHostService(_ => { Interlocked.Increment(ref first); return Task.CompletedTask; }),
                new DelegateHostService(_ => { Interlocked.Increment(ref second); return Task.CompletedTask; }),
            },
        });
        await using IHost lifetime = host;
        host.ReadingContext = () =>
        {
            // Hold the first caller on its next access after reading the initial state.
            if (Interlocked.Increment(ref reads) == 2)
            {
                entered.SetResult();
                release.Wait(_timeout).ShouldBeTrue();
            }
        };

        // Act
        Task start = Task.Run(() => lifetime.StartAsync(CancellationToken.None));
        await entered.Task.WaitAsync(_timeout);
        await lifetime.StartAsync(CancellationToken.None);
        release.Set();
        await start.WaitAsync(_timeout);

        // Assert
        first.ShouldBe(1);
        second.ShouldBe(1);
    }

    [Fact(DisplayName = displayPrefix + "A stop excludes start until the drain ends")]
    public async Task StartAsync_DuringStop_ShouldRefuseThenAllowRestart()
    {
        // Arrange
        var release = Gate();
        await using IHost host = WithStop(_ => release.Task);
        await host.StartAsync(CancellationToken.None);
        Task stop = host.StopAsync(CancellationToken.None);

        // Act
        Task start = host.StartAsync(CancellationToken.None);
        release.SetResult();
        await stop.WaitAsync(_timeout);

        // Assert
        var failure = await Should.ThrowAsync<InvalidOperationException>(() => start);
        failure.Message.ShouldBe("The host is stopping.");
        host.Context.State.ShouldBe(HostState.Stopped);
        await host.StartAsync(CancellationToken.None);
        host.Context.State.ShouldBe(HostState.Started);
    }

    [Fact(DisplayName = displayPrefix + "Dispose excludes start even while its own stop is pending")]
    public async Task StartAsync_DisposalStopping_ShouldRefuseUntilDisposalCanFinish()
    {
        // Arrange
        var release = Gate();
        var failure = new InvalidOperationException("disposal stop");
        IHost host = WithStop(_ => release.Task);
        await host.StartAsync(CancellationToken.None);
        Task dispose = host.DisposeAsync().AsTask();

        // Act
        Task start = host.StartAsync(CancellationToken.None);
        release.SetException(failure);
        var actual = await Should.ThrowAsync<InvalidOperationException>(() => dispose);
        await host.DisposeAsync();

        // Assert
        actual.ShouldBeSameAs(failure);
        await Should.ThrowAsync<ObjectDisposedException>(() => start);
        await Should.ThrowAsync<ObjectDisposedException>(() => host.StopAsync(CancellationToken.None));
    }

    [Fact(DisplayName = displayPrefix + "Stopped permits immediate restart with working shutdown")]
    public async Task StartAsync_AsSoonAsStopped_ShouldKeepNewShutdownCallback()
    {
        // Arrange
        var host = new TestHost(new TestHostOptions());
        await using IHost lifetime = host;
        TestHostContext context = host.Context;
        await lifetime.StartAsync(CancellationToken.None);

        // Act
        for (int round = 0; round < 500; round++)
        {
            using var restarted = new ManualResetEventSlim();
            Task stop = Task.Run(async () =>
            {
                // If the stop touches the context again after publishing Stopped, let the
                // restart win that race. Read state through the captured context on both sides.
                host.ReadingContext = () =>
                {
                    if (context.State == HostState.Stopped)
                    {
                        restarted.Wait(_timeout).ShouldBeTrue();
                    }
                };
                await lifetime.StopAsync(CancellationToken.None);
            });
            SpinWait.SpinUntil(() => context.State == HostState.Stopped, _timeout).ShouldBeTrue();
            host.ReadingContext = null;
            await lifetime.StartAsync(CancellationToken.None);
            restarted.Set();
            await stop.WaitAsync(_timeout);

            // Assert
            context.State.ShouldBe(HostState.Started);
            context.Shutdown();
        }
        await lifetime.StopAsync(CancellationToken.None);
        context.State.ShouldBe(HostState.Stopped);
    }

    [Fact(DisplayName = displayPrefix + "Run joining a start cancels that lifetime on shutdown")]
    public async Task RunAsync_DuringStart_ShouldCancelTheJoinedStart()
    {
        // Arrange
        var release = Gate();
        using var cancellation = new CancellationTokenSource();
        CancellationToken startup = default;
        await using IHost host = new TestHost(new TestHostOptions
        {
            ShutdownSignals = new TestShutdownSignals().Register,
            HostedServices =
            {
                new DelegateHostService(token =>
                {
                    startup = token;
                    return release.Task;
                }),
            },
        });
        Task start = host.StartAsync(CancellationToken.None);

        // Act
        Task run = host.RunAsync(cancellation.Token);
        cancellation.Cancel();
        bool cancelled = startup.IsCancellationRequested;
        release.SetResult();

        // Assert
        cancelled.ShouldBeTrue();
        await Should.ThrowAsync<OperationCanceledException>(() => start);
        await run.WaitAsync(_timeout);
        host.Context.State.ShouldBe(HostState.Failed);
    }

    [Fact(DisplayName = displayPrefix + "Run ends with the start it joined when that start fails first")]
    public async Task RunAsync_JoinedStartFailsFirst_ShouldEndWithoutStartingAgain()
    {
        // Arrange
        var release = Gate();
        var failure = new InvalidOperationException("start");
        var signals = new TestShutdownSignals();
        Task start = Task.CompletedTask;
        int attempts = 0;
        await using IHost host = new TestHost(new TestHostOptions
        {
            // A run registers its signals between its admission and its join. Fail the start there.
            ShutdownSignals = request =>
            {
                release.SetException(failure);
                SpinWait.SpinUntil(() => start.IsCompleted, _timeout).ShouldBeTrue();
                return signals.Register(request);
            },
            HostedServices =
            {
                new DelegateHostService(_ =>
                {
                    attempts++;
                    return release.Task;
                }),
            },
        });
        start = host.StartAsync(CancellationToken.None);

        // Act
        await host.RunAsync(CancellationToken.None).WaitAsync(_timeout);

        // Assert
        attempts.ShouldBe(1);
        (await Should.ThrowAsync<InvalidOperationException>(() => start)).ShouldBeSameAs(failure);
        signals.Disposals.ShouldBe(1);
    }

    [Fact(DisplayName = displayPrefix + "Run cannot start another lifetime during a stop")]
    public async Task RunAsync_DuringStop_ShouldRefuseWithoutRestarting()
    {
        // Arrange
        var release = Gate();
        var signals = new TestShutdownSignals();
        await using IHost host = new TestHost(new TestHostOptions
        {
            ShutdownSignals = signals.Register,
            HostedServices = { new DelegateHostService(_ => Task.CompletedTask, _ => release.Task) },
        });
        await host.StartAsync(CancellationToken.None);
        Task stop = host.StopAsync(CancellationToken.None);

        // Act
        Task run = host.RunAsync(new CancellationToken(canceled: true));
        release.SetResult();
        await stop.WaitAsync(_timeout);

        // Assert
        var failure = await Should.ThrowAsync<InvalidOperationException>(() => run);
        failure.Message.ShouldBe("The host is stopping.");
        signals.Registrations.ShouldBe(0);
        host.Context.State.ShouldBe(HostState.Stopped);
    }

    [Fact(DisplayName = displayPrefix + "Run on a started host drains on its own token")]
    public async Task RunAsync_AlreadyStarted_ShouldStopOnRunCancellation()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        await using IHost host = new TestHost(new TestHostOptions { ShutdownSignals = new TestShutdownSignals().Register });
        await host.StartAsync(CancellationToken.None);

        // Act
        Task run = host.RunAsync(cancellation.Token);
        cancellation.Cancel();
        await run.WaitAsync(_timeout);

        // Assert
        host.Context.State.ShouldBe(HostState.Stopped);
    }

    [Fact(DisplayName = displayPrefix + "Run on a started host drains on a process signal")]
    public async Task RunAsync_AlreadyStarted_ShouldStopOnSignal()
    {
        // Arrange
        var signals = new TestShutdownSignals();
        await using IHost host = new TestHost(new TestHostOptions { ShutdownSignals = signals.Register });
        await host.StartAsync(CancellationToken.None);

        // Act
        Task run = host.RunAsync(CancellationToken.None);
        signals.Raise();
        await run.WaitAsync(_timeout);

        // Assert
        host.Context.State.ShouldBe(HostState.Stopped);
        signals.Disposals.ShouldBe(1);
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TestHost WithStop(Func<CancellationToken, Task> stop)
        => new(new TestHostOptions { HostedServices = { new DelegateHostService(_ => Task.CompletedTask, stop) } });
}
