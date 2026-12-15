# Assimalign.Cohesion.Hosting Design

## Design intent

The Hosting package coordinates a host lifetime. Applications compose their own policies as
host services. The App kernel agent supplies the platform runtime contract through
`HostContext.ProgramRuntime`; hosting builders and service factories can read it during composition.
The common startup path invokes the agent's managed connection seam before starting hosted services.
See [Hosting.Agent design](../../Assimalign.Cohesion.Hosting.Agent/docs/DESIGN.md).

## Lifecycle coordinator

A normal start/stop cycle runs these phases:

`OnStartingAsync` → services `StartingAsync`/`StartAsync`/`StartedAsync` → `OnStartedAsync` →
running → `OnStoppingAsync` → services `StoppingAsync`/`StopAsync`/`StoppedAsync` →
`OnStoppedAsync`

Startup is dependency-sensitive: serial startup stops at the first failure, while configured
concurrent startup collects failures. Either path performs best-effort reverse-order compensation,
marks the host `Failed`, completes its run signals, and preserves the original startup exception.
This finalization also runs when startup budget setup or rollback service resolution/enumeration
throws. A retry executes a fresh attempt and surfaces a persistent failure again. Compared with
10.0.0-preview.1, such retries now throw instead of silently succeeding while stuck in `Starting`
(#1079; behavioral breaking change).

On failure, the coordinator disarms the startup timer and drains its shutdown registration before
compensation can dispose run state or clear the shutdown callback. Reporting therefore cannot
leave a startup timer targeting a rolled-back host, even when the hook outlasts the startup deadline.

After compensation and run-state reset, the coordinator invokes
`OnStartFailedAsync(Exception exception, CancellationToken cancellationToken = default)` exactly
once for each accepted startup that fails, except caller cancellation. A start is accepted when
`OnStartingAsync` completes successfully; a rejection from that hook has performed no service
startup and is not reported. An already-cancelled caller token is rejected before initialization
or `OnStartingAsync`, without consuming a derived host's lifecycle. Cancellation during accepted
startup still rolls back, but an `OperationCanceledException` with the caller token cancelled is
not reported. The same applies to a non-empty `AggregateException` whose flattened inner exceptions
are all `OperationCanceledException` instances (including `TaskCanceledException`). Empty aggregates,
mixed aggregates containing a genuine failure, and cancellations without a cancelled caller token
still report. Cancellation provenance is captured before rollback. A genuine non-cancellation
failure is still reported if caller cancellation races it; the original aggregate is propagated unchanged.
This protected virtual hook defaults to a completed task;
derived hosts may report the failure without reimplementing startup or rollback. The supplied
token is independent of startup and is signaled on reporting-budget expiry. The hook
receives the exception that the caller will observe, including the existing `HostStartupException`
translation when the readiness budget expires. Ordinary failures retain their identity and stack.
A successful start, repeated start while running, lifecycle rejection, later stop, or disposal
does not call it. Hosts that permit retries keep that behavior; each accepted failed retry reports once.

Reporting has a fixed **one-second budget**, starting when the invocation is queued after rollback.
Invocation runs on a dedicated background thread (`LongRunning` on the default task scheduler,
then `Unwrap`), so an override that blocks before returning its task cannot occupy the pool worker
needed to expire its own budget, even when the pool has only one worker. The returned asynchronous
task remains bounded and observed; its continuations use their normal scheduling. This costs one
thread per reported failed start, including hosts using the default no-op hook. No override detection
or reflection is used. Skipping the default hook would require explicit opt-in through another
protected contract or constructor registration; that extra surface is not justified for this failure
path. A synchronously blocked override retains its background thread until it returns.
The private `_startFailureReportingTimeout` constant deliberately does not reuse
`ShutdownTimeout`: service drain can be infinite, while diagnostics must never indefinitely withhold
the startup failure. A completed report is awaited; expiry propagates the original startup failure
and requests cancellation asynchronously, so even blocking or throwing cancellation callbacks cannot
hold the caller. This bounds reporting only, not service compensation.

A hook failure or reporting-budget `TimeoutException` does not replace the startup exception. It is attached as the exception object in
`exception.Data["Assimalign.Cohesion.Hosting.StartFailureHookException"]`. Attachment is best-effort:
if a custom exception's `Data` implementation rejects it, the original startup failure still
propagates. The host always retains the hook failure in its private `_startFailureHookException`
field for debugger inspection, including when attachment is unavailable, and clears that record
when the next start is accepted. This avoids introducing a second public failure result or coupling
the general host to one application's diagnostics transport.

An abandoned hook cannot be forcibly stopped. Its task and any asynchronous cancellation callback
faults are observed independently when they settle, even if the other task never completes;
the cancellation source is disposed after both settle. A late
fault does not mutate the exception already returned or the diagnostic record of a later start.
Overrides should cooperate with cancellation and avoid touching resources that the caller may
dispose after `StartAsync` returns. Reporting is best-effort; the original failure remains authoritative.

Known cleanup gap: `Host<TContext>.RollbackStartAsync` suppresses exceptions from compensating
service `StopAsync` calls without recording them. Preserving the startup failure is intentional,
but retaining those cleanup failures requires threading the primary failure through rollback and
handling several secondary failures; it is not a one-line, behavior-preserving change. This remains
a follow-up, separate from the startup-failure reporting hook.

Graceful shutdown is best-effort. Every service receives a stop attempt, in reverse registration
order or concurrently according to `StopServicesConcurrently`, and failures are reported after the
host reaches `Stopped`. Stopping an `Idle`, already stopping, `Stopped`, or compensated `Failed`
host is a no-op.

Per-run cancellation signals that shutdown should begin; it is not the graceful-drain budget.
`StopAsync` creates a fresh linked token and applies `ShutdownTimeout`, preventing the already
cancelled run token from pre-cancelling every service drain. Coordinator-owned reset makes a cleanly
stopped or compensated host restartable without relying on a derived hook calling `base`.

A run token already cancelled at entry performs one complete lifecycle: startup uses
`CancellationToken.None`, followed immediately by graceful shutdown with a fresh stop budget.
The run completes in `Stopped` after the normal lifecycle sequence. A startup failure still
rolls back to `Failed` and propagates. Both the concrete host and the plain `IHost` extension own
this semantic; applications need no shadows. Stop completion is joined only if stopping actually
began, so a rejected stop cannot strand a run on a completion signal that will never fire.

`IHostContext.WaitForShutdownAsync` is the public lifecycle observation seam. It completes when
shutdown is requested or the current lifetime begins stopping, stops, or fails; cancelling one
wait abandons only that caller and does not signal the host. A later start creates a fresh signal.

## Shutdown signals

`RunAsync` owns the process's shutdown signals for the duration of the run. It registers SIGINT,
SIGQUIT and SIGTERM through `PosixSignalRegistration`, cancels each signal's default action, and
requests the run's shutdown instead by cancelling a token linked to the caller's. A signal therefore
takes the caller's cancellation path: before the host has started it cancels the start, and
afterward it drains the host within `ShutdownTimeout`. `RunAsync` then returns, and the process
exits when its entry point does. A platform that delivers no such signal, such as a browser,
registers none, and a host started with `StartAsync` registers none: a nested host and a test host
never compete with the outer run for them. Each run registers afresh and removes its handlers when it
ends. `ShutdownTimeout` should stay below the platform's grace period between SIGTERM and SIGKILL
(30 seconds by default on Kubernetes).

A run inside an `AppEnvironmentScope` (Core, 2026-10-29) registers on the scope’s `Shutdown` token.
The outer host owns process signals and cancels the scoped token to stop the program.
Core's `AppEnvironment.RegisterShutdown` handles the registration. Hosting's internal
`HostShutdownSignals` keeps the test seam and the never-throwing request that cancels the run.

Before this (2026-10-28), nothing in Hosting handled a signal. SIGTERM, which Kubernetes and Docker
send to stop a container, ended the process without stopping the host and cut off in-flight work.

*Rejected:* a public pipeline around `RunAsync` (`HostContext.Runner` with `IHostRunner`,
`IHostRun`, and `IHostRunObserver`, removed 2026-10-28). It existed for the retired
resource-process contract: readiness lines on stdout, signal subscription, sysexits exit codes, and a
per-run shutdown timeout. It ran only for `RunAsync`, so a host started any other way bypassed it.
`IHostLifecycleService` reports every transition on every start path, and signals are now the host's
own. *Not yet:* an opt-out for an application that handles signals itself.

## Nested host composition

`IHost.AsService()` returns an internal `HostToServiceWrapper(IHost)` exposed only as an
`IHostService`. Its `StartAsync` awaits the nested host's complete startup and returns only when the
child reports `Started`, so the parent cannot report readiness early. The parent's startup token
also bounds the await even for an external `IHost` implementation that does not itself observe the
token; expiry is surfaced by the parent as `HostStartupException`.

The wrapper retains the raw child startup operation for that nested lifetime. If the parent's
bounded readiness wait ends while an external child is still starting, parent rollback records a
deferred stop, makes an immediate best-effort stop request, and returns without awaiting the
unbounded child operation. When that operation eventually settles, the wrapper retries the stop for
a still-`Starting` or `Started` child, even when the outer token has already expired. A child that
starts after the outer budget therefore cannot escape as a running orphan, and the incomplete
cleanup prevents the same wrapper from beginning a new nested lifetime.

Stopping the wrapper passes the parent's still-live drain token to the child. The child's own
`ShutdownTimeout` is linked inside its `StopAsync`, making the effective budget the shorter of the
remaining parent budget and the child's budget. One stop task is retained per nested lifetime so
concurrent callers join the same child drain and observe the same failure. Serial parent shutdown
uses the host's normal reverse-registration traversal; strict reverse dependency order therefore
requires `StopServicesConcurrently` to remain disabled.

Shutdown-budget tests observe cancellation separately from completion: a child stop delegate can
report its cancelled token before the child reaches `Stopped`. State assertions therefore await
that state for both hosts under the test timeout, while the shorter parent budget still bounds the
child drain. This changes only test synchronization, with no runtime change from 10.0.0-preview.1.

Nesting is lifecycle composition, not process-policy composition. The wrapper calls only the
child's `StartAsync` and `StopAsync`, so a nested host never registers the process's shutdown
signals; only the outer host's direct `RunAsync` owns them. Child startup and stop failures flow
through the wrapper and fault the parent's complete run.

### Stop join and per-run stop ownership

The active run owns a stop-completion signal and a stop-begun marker. When an external caller invokes
`IHost.StopAsync`, the state transition marks that run as stopping and wakes the parked run. The
run sees that stopping already began, does not call `StopAsync` again, waits for the same completion,
and observes the same stop exception. Disposal uses the same behavior rather than racing a second
teardown.

These fields belong to one run's internal state. After completion the host clears it; a subsequent
run receives a fresh marker and completion signal. This prevents stop state from leaking across
restarts.

## Service execution menu

The host supplies lifecycle, not a global scheduler. Each service chooses its execution shape:

| Work | Type | Completion joined by `StopAsync` |
| --- | --- | --- |
| Asynchronous I/O loop | `BackgroundService` | The real task returned by `ExecuteAsync` |
| Synchronous blocking loop | `DedicatedThreadService` | The owned background OS thread |
| Component owning multiple loops or threads | Direct `IHostService` implementation | The component's explicit stop task |

Both base classes signal their work token and join the real work. Cooperative cancellation is a
clean stop; other faults surface to the host. A timed-out join retains run state so a later stop can
join the same work.

Hosting depends on Core and Hosting.Agent and ships in the base `Assimalign.Cohesion.App` framework.

## Non-goals

- Other signals, and shutdown signals outside a run: Hosting registers SIGINT, SIGQUIT and SIGTERM
  only while `RunAsync` runs.
- Health checks. A Web application serves health endpoints through Web.Health.
- Dependency injection, configuration, logging, and HTTP delivery belong to their respective
  packages.
- Hosting does not install a synchronization context or task scheduler.

## Environment names

Host environment predicates use ordinal case-insensitive matching. `IsLocal()` identifies the
developer-machine environment; `IsDevelopment()` identifies an ordinary deployable environment
and grants no developer-only fallback. Names come from `AppEnvironment.Keys`; plain-host and
Core unset defaults remain Production.

## Local run files

The internal [RunFiles module](../shared/RunFiles) defines the
[version 1 snapshot](../../../../assets/schemas/cohesion.run.json) for local resource discovery.
[Database.Hosting](../../../../resources/Database/Assimalign.Cohesion.Database.Hosting/docs/DESIGN.md#local-connection-file),
[Web.Hosting](../../../../resources/Web/Assimalign.Cohesion.Web.Hosting/docs/DESIGN.md#local-run-file)
and [Ide.Database](../../../../tooling/Ide/Assimalign.Cohesion.Ide.Database/docs/DESIGN.md#running-locally)
link it as shared source. Each assembly gets private types in `Assimalign.Cohesion.Hosting.Internal`.
The generic host itself has no publication policy or dependency on resource assemblies.

`ConnectionFile` reads and writes UTF-8 JSON explicitly, with a 1 MiB limit, up to 64
resources and strings up to 512 characters. The resource kind selects the database or
Web fields. Unknown properties and kinds are skipped. A reader can select one kind before
decoding its fields, so the Database tool never needs to materialize a Web route table.
Process checks pair the PID with the UTC start time, allowing two seconds of clock skew.

Each runtime owns its sequence counter, event source, error messages and application-local
lock. Its publisher captures resources after startup and uses `RunFilePublisher<TContext>`
for the shared file operations. The writer refuses a linked run directory, enforces owner-only
permissions on Unix (`0700` directory, `0600` file), sweeps dead processes' files and flushes
a unique temporary file in the same directory before atomic replacement. The move and stop
share the application's lock so a late publish cannot recreate a stopped program's file.
The runtime removes only its own file. The Web suffix separates the two runtimes' sequences
when both programs have the same PID and entry assembly.

## Startup-hook rejection (Phase 29)

A failure in `OnStartingAsync` consumes no service lifecycle work. The host resets
its run signal and marks the attempt failed, but does not call service `StopAsync`
for an attempt that never reached service startup. This lets area hosts enforce
terminal lifecycle rules without stopping the prior run's services a second time.
Once the hook succeeds, existing rollback still stops services in reverse order
on lifecycle/startup failure. The generic host retains its supported restart behavior.
