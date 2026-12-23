using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Hosting.Internal;

namespace Assimalign.Cohesion.Hosting;

/// <summary>
/// Provides an abstract base class for hosting and managing the lifecycle of services within a configurable execution
/// context.
/// </summary>
/// <remarks>
/// The Host<TContext> class coordinates the startup, execution, and shutdown of hosted services,
/// managing their lifecycle events and state transitions. It is intended to be subclassed to implement specific hosting
/// behaviors and to provide a strongly-typed context for hosted services. Thread safety and proper disposal are managed
/// internally. Derived classes should override lifecycle methods to customize startup and shutdown logic as
/// needed.
/// </remarks>
/// <typeparam name="TContext">The type of the host context used by the host. Must derive from HostContext.</typeparam>
public abstract class Host<TContext> : IHost, IHostRunDispatcher where TContext : HostContext
{
    // Diagnostics must remain bounded even when the service drain budget is infinite.
    private static readonly TimeSpan _startFailureReportingTimeout = TimeSpan.FromSeconds(1);
    private readonly HostOptions<TContext> _options;

    private readonly Lock _lifecycle = new();
    private CancellationTokenSource? _shutdown;
    private HostRun? _hostRun;
    private Task _starting = Task.CompletedTask;
    private Task _stopping = Task.CompletedTask;
    private Exception? _startFailureHookException;
    private bool _disposing;
    private bool _isDisposed;

    protected Host(HostOptions<TContext> options)
    {
        _options = ArgumentNullException.ThrowIfNull<HostOptions<TContext>>(options);
    }

    public HostId Id => Context.HostId;
    public abstract TContext Context { get; }
    IHostContext IHost.Context => Context;

    internal Exception? StartFailureHookException => _startFailureHookException;

    Task IHost.StartAsync(CancellationToken cancellationToken)
        => StartOrJoinAsync(cancellationToken);

    private async Task StartOrJoinAsync(CancellationToken token, HostRun? run = null)
    {
        TContext context = Context;
        TaskCompletionSource? owner = null;
        Task starting;
        Task? shutdownRequested;
        CancellationTokenSource shutdown;
        // A pre-cancelled run still starts once and drains immediately.
        CancellationToken startToken = run is not null && token.IsCancellationRequested ? CancellationToken.None : token;
        lock (_lifecycle)
        {
            // The lifetime this run joined can end before the run gets here.
            if (run is not null && (run != _hostRun || run.HasBegunStopping)) { return; }
            ObjectDisposedException.ThrowIf(_disposing, this);

            switch (context.State)
            {
                case HostState.Stopping:
                    throw new InvalidOperationException(ErrorMessages.HostStopping);
                case HostState.Starting:
                case HostState.Started:
                    if (run is null) { return; }
                    shutdown = _shutdown!;
                    break;
                default:
                    startToken.ThrowIfCancellationRequested();
                    owner = Track(ref _starting);
                    _shutdown = shutdown = new CancellationTokenSource();
                    context.BeginStart(() => HostShutdownSignals.RequestShutdown(shutdown));
                    break;
            }
            starting = _starting;
            shutdownRequested = run is null ? null : context.WaitForShutdownAsync();
        }

        if (owner is not null)
        {
            try
            {
                await StartServicesAsync(startToken, shutdown, starting).ConfigureAwait(false);
            }
            finally
            {
                owner.SetResult();
            }
        }
        else
        {
            // A run joining someone else's start can cancel that start, even while a
            // service is waiting for cancellation. Target only the captured lifetime.
            using var registration = token.Register(() => HostShutdownSignals.RequestShutdown(shutdown));
            await starting.ConfigureAwait(false);
        }

        if (shutdownRequested is not null)
        {
            try
            {
                await shutdownRequested.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancellation after readiness asks the run to drain with a fresh budget.
            }
        }
    }

    private async Task StartServicesAsync(
        CancellationToken callerCancellationToken,
        CancellationTokenSource shutdown,
        Task attempt)
    {
        using var startupTimeoutSource = new CancellationTokenSource();
        bool serviceStartupEntered = false;
        try
        {
            if (_options.StartupTimeout != Timeout.InfiniteTimeSpan)
            {
                startupTimeoutSource.CancelAfter(_options.StartupTimeout);
            }

            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(
                callerCancellationToken,
                shutdown.Token,
                startupTimeoutSource.Token);

            CancellationToken cancellationToken = cancellationTokenSource.Token;

            TContext context = Context;
            // Notify context waiters on caller cancellation or startup timeout too.
            using CancellationTokenRegistration startupCancellationRegistration =
                cancellationToken.Register(context.Shutdown);

            await OnStartingAsync(cancellationToken).ConfigureAwait(false);
            _startFailureHookException = null;
            serviceStartupEntered = true;

            List<Exception> exceptions = new();
            bool concurrent = _options.StartServicesConcurrently;
            bool abortOnFirstException = !concurrent;

            IEnumerable<IHostService> services = context.HostedServices;
            IEnumerable<IHostLifecycleService>? lifecycleServices = GetLifecycleServices(services);

            if (lifecycleServices is not null)
            {
                await ForeachService(
                    lifecycleServices,
                    cancellationToken,
                    concurrent,
                    abortOnFirstException,
                    exceptions,
                    (service, token) => service.StartingAsync(token)
                ).ConfigureAwait(false);

                ThrowIfError();
            }

            await ForeachService(
                services,
                cancellationToken,
                concurrent,
                abortOnFirstException,
                exceptions,
                (service, token) => service.StartAsync(token))
                .ConfigureAwait(false);

            ThrowIfError();

            if (lifecycleServices is not null)
            {
                await ForeachService(
                    lifecycleServices,
                    cancellationToken,
                    concurrent,
                    abortOnFirstException,
                    exceptions,
                    (service, token) => service.StartedAsync(token))
                    .ConfigureAwait(false);

                ThrowIfError();
            }

            // Once Started is visible a direct stop can end this lifetime, even from
            // OnStartedAsync. No startup callback may then target a later lifetime.
            startupCancellationRegistration.Dispose();
            lock (_lifecycle)
            {
                // A service may have ignored cancellation. Never publish readiness after it.
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposing) { throw new OperationCanceledException(cancellationToken); }
                context.SetState(HostState.Started);
            }

            await OnStartedAsync(cancellationToken).ConfigureAwait(false);

            void ThrowIfError()
            {
                if (exceptions.Count > 0)
                {
                    if (exceptions.Count == 1)
                    {
                        // Rethrow if it's a single error
                        Exception exception = exceptions[0];
                        ExceptionDispatchInfo.Capture(exception).Throw();
                    }
                    else
                    {
                        throw new AggregateException(ErrorMessages.ServiceStartFailures, exceptions);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            // Capture cancellation provenance before rollback. Compensation can legitimately
            // run past StartupTimeout; that later timer edge must not relabel an unrelated
            // cancellation that originally failed startup.
            bool startupTimedOut = exception is OperationCanceledException &&
                !callerCancellationToken.IsCancellationRequested &&
                startupTimeoutSource.IsCancellationRequested &&
                _options.StartupTimeout != Timeout.InfiniteTimeSpan;
            bool callerCancelled = IsCallerCancellation(exception, callerCancellationToken);

            // The startup registration and linked token source are declared in the try block,
            // so they were disposed before this handler ran: disposing the registration joined
            // any Shutdown callback in flight, before rollback disposes the run source and clears
            // the callback it targets. Stop new timer edges too.
            startupTimeoutSource.CancelAfter(Timeout.InfiniteTimeSpan);

            // A failed or cancelled start must not wedge the host in Starting with
            // partially-started services leaked: compensate, mark Failed, rethrow.
            await RollbackStartAsync(serviceStartupEntered, shutdown).ConfigureAwait(false);

            Exception startFailure = startupTimedOut
                ? new HostStartupException(
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.HostStartupTimeout, Id, _options.StartupTimeout),
                    exception)
                : exception;

            if (serviceStartupEntered && !callerCancelled)
            {
                await ReportStartFailureAsync(startFailure, attempt).ConfigureAwait(false);
            }

            if (startupTimedOut)
            {
                ExceptionDispatchInfo.Capture(startFailure).Throw();
            }

            throw;
        }
    }

    private static bool IsCallerCancellation(Exception exception, CancellationToken callerCancellationToken)
    {
        if (!callerCancellationToken.IsCancellationRequested) { return false; }
        if (exception is OperationCanceledException) { return true; }
        if (exception is not AggregateException aggregate) { return false; }

        // Concurrent services (or a composed service) can wrap cancellation in aggregates.
        // Flatten first, but never classify an empty aggregate or a mixed failure as cancellation.
        var failures = aggregate.Flatten().InnerExceptions;
        return failures.Count > 0 && failures.All(static failure => failure is OperationCanceledException);
    }

    private async Task ReportStartFailureAsync(Exception startFailure, Task attempt)
    {
        var reportingCancellation = new CancellationTokenSource();
        // An override can block before returning its Task. Use a dedicated thread so it
        // cannot hold the pool worker needed to expire its own reporting budget.
        Task reporting = Task.Factory.StartNew(
            () => OnStartFailedAsync(startFailure, reportingCancellation.Token),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        try
        {
            await reporting.WaitAsync(_startFailureReportingTimeout).ConfigureAwait(false);
        }
        catch (Exception hookException)
        {
            // Includes budget expiry. A reporting failure never replaces the start failure.
            lock (_lifecycle)
            {
                // A retry can already be running. Attach the old report only to its own failure.
                if (_starting == attempt) { _startFailureHookException = hookException; }
            }
            try
            {
                startFailure.Data["Assimalign.Cohesion.Hosting.StartFailureHookException"] = hookException;
            }
            catch (Exception)
            {
                // The current attempt also keeps its report for debugger inspection.
            }
        }
        finally
        {
            // CancelAsync isolates even a blocking/throwing cancellation callback. Observe
            // each task independently: WhenAll alone retains faults until BOTH settle, so
            // a never-completing hook could leave a cancellation fault unobserved at collection.
            // The final continuation owns disposal; no late completion
            // mutates the returned exception or a newer attempt's diagnostic record.
            Task cancellation = reporting.IsCompleted ? Task.CompletedTask : reportingCancellation.CancelAsync();
            _ = Task.WhenAll(ObserveStartFailureTaskAsync(reporting), ObserveStartFailureTaskAsync(cancellation))
                .ContinueWith(static (completed, state) =>
            {
                _ = completed.Exception;
                ((CancellationTokenSource)state!).Dispose();
            }, reportingCancellation, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static Task ObserveStartFailureTaskAsync(Task task)
        => task.ContinueWith(static completed => { _ = completed.Exception; }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    Task IHost.StopAsync(CancellationToken cancellationToken)
        => StopAsyncCore(cancellationToken, checkDisposed: true);

    private async Task StopAsyncCore(CancellationToken token, bool checkDisposed = false, HostRun? expected = null)
    {
        TContext context = Context;
        HostRun? run;
        TaskCompletionSource owner;
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(checkDisposed && _isDisposed, this);
            run = _hostRun;
            if (expected is not null && run != expected) { return; }
            if (!context.TryBeginStop(run is null ? null : run.BeginStopping)) { return; }
            owner = Track(ref _stopping);
        }

        Exception? failure = null;
        try
        {
            await StopServicesAsync(token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            run?.CompleteStop(failure);
            owner.SetResult();
        }
    }

    private async Task StopServicesAsync(CancellationToken cancellationToken)
    {
        using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var exceptions = new List<Exception>();
        try
        {
            if (_options.ShutdownTimeout != Timeout.InfiniteTimeSpan)
            {
                cancellationTokenSource.CancelAfter(_options.ShutdownTimeout);
            }

            cancellationToken = cancellationTokenSource.Token;
            await DrainServicesAsync(cancellationToken, exceptions).ConfigureAwait(false);
        }
        finally
        {
            Reset(HostState.Stopped);
        }

        await OnStoppedAsync(cancellationToken).ConfigureAwait(false);

        if (exceptions.Count == 1)
        {
            ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
        }
        if (exceptions.Count > 1)
        {
            throw new AggregateException(ErrorMessages.ServiceStopFailures, exceptions);
        }
    }

    private async Task DrainServicesAsync(CancellationToken cancellationToken, List<Exception> exceptions)
    {
        try
        {
            await OnStoppingAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            // Publishing Stopped permits an immediate restart. Drain the services first.
            exceptions.Add(failure);
        }

        bool concurrent = _options.StopServicesConcurrently;

        // Shutdown is best-effort: a failing service must not leak the ones behind it, so
        // the abort policy is not coupled to the concurrency flag. Failures are collected
        // and thrown together after every service has been given its stop.
        const bool abortOnFirstException = false;

        IEnumerable<IHostService> services = Context.HostedServices.Reverse();
        IEnumerable<IHostLifecycleService>? lifecycleServices = GetLifecycleServices(services);

        if (lifecycleServices is not null)
        {
            await ForeachService(
                lifecycleServices,
                cancellationToken,
                concurrent,
                abortOnFirstException,
                exceptions,
                (service, token) => service.StoppingAsync(token))
                .ConfigureAwait(false);
        }

        await ForeachService(
            services,
            cancellationToken,
            concurrent,
            abortOnFirstException,
            exceptions,
            (service, token) => service.StopAsync(token))
            .ConfigureAwait(false);

        if (lifecycleServices is not null)
        {
            await ForeachService(
                lifecycleServices,
                cancellationToken,
                concurrent,
                abortOnFirstException,
                exceptions,
                (service, token) => service.StoppedAsync(token))
                .ConfigureAwait(false);
        }
    }

    void IDisposable.Dispose()
    {
        (this as IAsyncDisposable).DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await DisposeAsync(disposing: true).ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Starts the host or joins a start in progress or a running host, then waits for shutdown and drains the services.
    /// </summary>
    /// <param name="cancellationToken">Signals a shutdown request for this run.</param>
    /// <returns>A task that represents the complete host run.</returns>
    /// <exception cref="ObjectDisposedException">Disposal has begun.</exception>
    /// <exception cref="InvalidOperationException">The host is stopping or another run is active.</exception>
    /// <remarks>
    /// <para>
    /// This member and the <see cref="IHost"/> extension share the same run coordinator.
    /// A token already cancelled at entry starts the host with an uncancelled startup token,
    /// then immediately drains it with a fresh stop budget. Startup failures still propagate.
    /// </para>
    /// <para>
    /// While the run is active, the process's shutdown signals (SIGINT, SIGQUIT and SIGTERM) request
    /// a graceful shutdown instead of ending the process, exactly as cancelling
    /// <paramref name="cancellationToken"/> does: the host drains within
    /// <see cref="HostOptions{TContext}.ShutdownTimeout"/> and this method returns.
    /// <c>StartAsync</c> alone registers no signal handlers.
    /// </para>
    /// <para>
    /// A run inside an <see cref="AppEnvironmentScope"/> shares its process with other programs, so
    /// it stops on the scope's <see cref="AppEnvironmentScope.Shutdown"/> instead of the process's
    /// signals, which belong to the host of programs that entered the scope.
    /// </para>
    /// </remarks>
    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        return RunHostAsync(cancellationToken);
    }

    Task IHostRunDispatcher.RunAsync(CancellationToken cancellationToken)
    {
        return RunHostAsync(cancellationToken);
    }

    private Task RunHostAsync(CancellationToken cancellationToken)
    {
        TContext context = Context;
        HostRun run;
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposing, this);
            if (context.State == HostState.Stopping)
            {
                return Task.FromException(new InvalidOperationException(ErrorMessages.HostStopping));
            }
            if (_hostRun is not null)
            {
                return Task.FromException(new InvalidOperationException(ErrorMessages.HostRunActive));
            }
            _hostRun = run = new HostRun();
        }

        return RunUntilShutdownAsync(run, cancellationToken);
    }

    // A shutdown signal cancels the run's token, so it takes the caller's cancellation path: before
    // the host has started it cancels the start, and afterward it drains the host.
    private async Task RunUntilShutdownAsync(HostRun hostRun, CancellationToken cancellationToken)
    {
        try
        {
            using var shutdownSignal = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using (_options.ShutdownSignals(() => HostShutdownSignals.RequestShutdown(shutdownSignal)))
            {
                await StartOrJoinAsync(shutdownSignal.Token, hostRun).ConfigureAwait(false);
                await StopAsyncCore(CancellationToken.None, expected: hostRun).ConfigureAwait(false);
                if (hostRun.HasBegunStopping)
                {
                    await hostRun.WaitForStopAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            lock (_lifecycle)
            {
                if (_hostRun == hostRun) { _hostRun = null; }
            }
        }
    }

    /// <summary>
    /// A lifecycle hook invoked after the host enters <see cref="HostState.Starting"/> and
    /// before any hosted service is started.
    /// </summary>
    /// <param name="cancellationToken">Aborts the startup if signaled.</param>
    /// <returns>A task that completes when the hook has finished.</returns>
    protected virtual Task OnStartingAsync(CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// A lifecycle hook invoked after every hosted service has started and the host has
    /// entered <see cref="HostState.Started"/>.
    /// </summary>
    /// <param name="cancellationToken">Aborts the startup if signaled.</param>
    /// <returns>A task that completes when the hook has finished.</returns>
    protected virtual Task OnStartedAsync(CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// A lifecycle hook invoked once after an accepted, failed startup has been rolled back and the
    /// host has entered <see cref="HostState.Failed"/>.
    /// </summary>
    /// <param name="exception">The startup failure that will propagate to the caller.</param>
    /// <param name="cancellationToken">An independent token signaled when the one-second reporting budget expires.</param>
    /// <returns>A task that completes when failure reporting has finished.</returns>
    /// <remarks>
    /// The default implementation does nothing. Acceptance means OnStartingAsync completed.
    /// Caller cancellation (a cancellation exception or a non-empty flattened aggregate containing
    /// only cancellations, with the caller token cancelled) and OnStartingAsync rejection do not
    /// invoke this hook. Mixed aggregates still report. The coordinator
    /// invokes it on a dedicated thread after resetting run state and waits at most one second, independent
    /// of startup and shutdown budgets. A hook failure or reporting timeout never replaces the startup failure; it is attached
    /// to <see cref="Exception.Data"/> under
    /// <c>Assimalign.Cohesion.Hosting.StartFailureHookException</c> when that dictionary permits it.
    /// The host also retains the hook failure privately for debugger inspection until the
    /// next accepted start, including when diagnostic attachment is unavailable.
    /// An abandoned hook may continue; its late fault is observed without changing the returned
    /// exception or a later attempt's record. Overrides should honor the reporting token and avoid
    /// accessing disposed resources. Existing startup-timeout translation to <see cref="HostStartupException"/> still applies.
    /// </remarks>
    protected virtual Task OnStartFailedAsync(Exception exception, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// A lifecycle hook invoked after the host enters <see cref="HostState.Stopping"/> and
    /// before any hosted service is stopped. Use it to begin draining work (connection
    /// drain, flush, checkpoint) ahead of service shutdown.
    /// </summary>
    /// <param name="cancellationToken">The shutdown budget; signaled when <see cref="HostOptions{TContext}.ShutdownTimeout"/> expires.</param>
    /// <returns>A task that completes when the hook has finished.</returns>
    protected virtual Task OnStoppingAsync(CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// A lifecycle hook invoked after every hosted service has stopped and the host has
    /// entered <see cref="HostState.Stopped"/>. Run-state has already been reset by the
    /// coordinator, so overrides need no base call for the host to restart cleanly.
    /// </summary>
    /// <param name="cancellationToken">The shutdown budget; signaled when <see cref="HostOptions{TContext}.ShutdownTimeout"/> expires.</param>
    /// <returns>A task that completes when the hook has finished.</returns>
    protected virtual Task OnStoppedAsync(CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    protected virtual async ValueTask DisposeAsync(bool disposing)
    {
        TContext context = Context;
        Task starting;
        CancellationTokenSource? shutdown;
        lock (_lifecycle)
        {
            if (_isDisposed) { return; }
            _disposing = true;
            starting = _starting;
            shutdown = context.State == HostState.Starting ? _shutdown : null;
        }

        if (disposing)
        {
            if (shutdown is not null) { HostShutdownSignals.RequestShutdown(shutdown); }
            await starting.ConfigureAwait(false);
            await StopAsyncCore(CancellationToken.None).ConfigureAwait(false);
            Task stopping;
            lock (_lifecycle) { stopping = _stopping; }
            await stopping.ConfigureAwait(false);
        }

        lock (_lifecycle) { _isDisposed = true; }
    }

    // A restart may overlap the previous failure report or stopped hook. Disposal
    // waits for both. Only the caller running the operation receives its failure.
    private static TaskCompletionSource Track(ref Task pending)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pending = pending.IsCompleted ? completion.Task : Task.WhenAll(pending, completion.Task);
        return completion;
    }

    /// <summary>
    /// Best-effort compensation for a failed or cancelled start: stops whatever managed to
    /// start (newest first, without the lifecycle stop ceremony), unparks a waiting
    /// <c>RunAsync</c>, resets run-state, and marks the host <see cref="HostState.Failed"/>.
    /// Rollback failures are swallowed so they never mask the original fault, which the
    /// caller rethrows.
    /// </summary>
    private async Task RollbackStartAsync(bool serviceStartupEntered, CancellationTokenSource shutdown)
    {
        // OnStartedAsync can fail after a caller began (or finished) the stop.
        // Only one of the stop and rollback may drain this lifetime.
        TContext context = Context;
        lock (_lifecycle)
        {
            if (_shutdown != shutdown || context.State == HostState.Stopping) { return; }
            context.TryBeginStop();
        }

        try
        {
            using var cancellationTokenSource = new CancellationTokenSource(_options.ShutdownTimeout);

            // A rejected OnStarting hook has not entered any service lifecycle. In
            // particular, a terminal host guard must not stop last run's services again.
            if (serviceStartupEntered)
            {
                foreach (IHostService service in context.HostedServices.Reverse())
                {
                    try
                    {
                        await service.StopAsync(cancellationTokenSource.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort teardown on the failure path; the original start fault is
                        // what the caller must observe.
                    }
                }
            }
        }
        catch
        {
            // Resolving/enumerating services and creating the rollback budget are also
            // best-effort. Neither may replace the original startup exception.
        }
        finally
        {
            Reset(HostState.Failed);
        }
    }

    private void Reset(HostState state)
    {
        TContext context = Context;
        CancellationTokenSource? shutdown;
        lock (_lifecycle)
        {
            shutdown = _shutdown;
            _shutdown = null;
            _hostRun = null;
            context.ClearShutdownCallback();
            context.SetState(state);
        }
        // Disposal can wait for a callback in flight.
        shutdown?.Dispose();
    }

    private static List<IHostLifecycleService>? GetLifecycleServices(IEnumerable<IHostService> services)
    {
        List<IHostLifecycleService>? lifecycleServices = null;

        foreach (var service in services)
        {
            if (service is IHostLifecycleService lifecycleService)
            {
                lifecycleServices ??= new List<IHostLifecycleService>();
                lifecycleServices.Add(lifecycleService);
            }
        }

        return lifecycleServices;
    }
    private static async Task ForeachService<T>(
        IEnumerable<T> services,
        CancellationToken token,
        bool concurrent,
        bool abortOnFirstException,
        List<Exception> exceptions,
        Func<T, CancellationToken, Task> operation)
    {
        if (concurrent)
        {
            // The beginning synchronous portions of the implementations are run serially in registration order for
            // performance since it is common to return Task.Completed as a noop.
            // Any subsequent asynchronous portions are grouped together and run concurrently.
            List<Task>? tasks = null;

            foreach (T service in services)
            {
                Task task;
                try
                {
                    task = operation(service, token);
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex); // Log exception from sync method.
                    continue;
                }

                if (task.IsCompleted)
                {
                    if (task.Exception is not null)
                    {
                        exceptions.AddRange(task.Exception.InnerExceptions); // Log exception from async method.
                    }
                    else if (task.IsCanceled)
                    {
                        exceptions.Add(new TaskCanceledException(task));
                    }
                }
                else
                {
                    // The task encountered an await; add it to a list to run concurrently.
                    tasks ??= new();
                    tasks.Add(task);
                }
            }

            if (tasks is not null)
            {
                Task groupedTasks = Task.WhenAll(tasks);

                try
                {
                    await groupedTasks.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (groupedTasks.IsFaulted)
                    {
                        exceptions.AddRange(groupedTasks.Exception.InnerExceptions);
                    }
                    else
                    {
                        exceptions.Add(ex);
                    }
                }
            }
        }
        else
        {
            foreach (T service in services)
            {
                try
                {
                    await operation(service, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                    if (abortOnFirstException)
                    {
                        return;
                    }
                }
            }
        }
    }
}
