# Assimalign.Cohesion.Hosting Design

## Design intent

The Hosting package coordinates a host lifetime. Applications compose their own policies as
host services.

## Lifecycle coordinator

A normal start/stop cycle runs these phases:

`OnStartingAsync` → services `StartingAsync`/`StartAsync`/`StartedAsync` → `OnStartedAsync` →
running → `OnStoppingAsync` → services `StoppingAsync`/`StopAsync`/`StoppedAsync` →
`OnStoppedAsync`

Startup is dependency-sensitive: serial startup stops at the first failure, while configured
concurrent startup collects failures. Either path performs best-effort reverse-order compensation,
marks the host `Failed`, completes its run signals, and preserves the original startup exception.
This finalization also runs when startup budget setup or rollback service resolution/enumeration
throws. Each retry starts a fresh attempt and throws again if the failure persists (#1079).

On failure, the coordinator disarms the startup timer and drains its shutdown registration before
compensation can dispose run state or clear the shutdown callback. Reporting therefore cannot
leave a startup timer targeting a rolled-back host, even when the hook outlasts the startup deadline.

After compensation and run-state reset, the coordinator invokes
`OnStartFailedAsync(Exception exception, CancellationToken cancellationToken = default)` exactly
once for a failed start that entered service startup, except on caller cancellation.
If `OnStartingAsync` rejects the start, the host has no services to roll back and no failure to
report. A caller token cancelled at entry leaves the state unchanged and skips `OnStartingAsync`.
Cancellation during service startup still triggers rollback. The host skips the report for an
`OperationCanceledException` when the caller's token is cancelled. The same applies to a non-empty
`AggregateException` whose flattened inner exceptions are all `OperationCanceledException` instances (including `TaskCanceledException`). Empty aggregates,
mixed aggregates containing a genuine failure, and cancellations without a cancelled caller token
still report. Cancellation provenance is captured before rollback. A genuine non-cancellation
failure is still reported if caller cancellation races it; the original aggregate is propagated unchanged.
This protected virtual hook defaults to a completed task;
derived hosts may report the failure without reimplementing startup or rollback. The supplied
token is independent of startup and is signaled on reporting-budget expiry. The hook
receives the exception that the caller will observe, including the `HostStartupException`
translation when the readiness budget expires. Ordinary failures retain their identity and stack.
A stop or disposal has no failure hook of its own. A start cancelled by disposal reports its
failure if it entered service startup and the caller did not request cancellation.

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
propagates. The host keeps the current attempt's hook failure in `_startFailureHookException`
for debugger inspection, even when attachment fails. A retry clears that field when it enters
service startup. A report from an earlier attempt cannot overwrite it. This avoids introducing a second public failure result or coupling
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

Only a `Started` host accepts a stop. Every service gets a stop attempt even if
`OnStoppingAsync` fails. The host stops services in reverse registration order or concurrently
according to `StopServicesConcurrently`. It reports failures after reaching `Stopped`.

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

## Concurrent lifecycle calls

| Call | Idle, Stopped, Failed | Starting | Started | Stopping | Disposal has begun |
| --- | --- | --- | --- | --- | --- |
| Start | Starts | Returns | Returns | `InvalidOperationException` | `ObjectDisposedException` |
| Stop | Returns | Returns | Stops | Returns | Follows the current state |
| Run | Runs | Joins | Joins | `InvalidOperationException` | `ObjectDisposedException` |
| Dispose | Disposes | Cancels startup and waits | Stops | Waits for the stop | Waits for the work to finish |

One lock covers the decision to start or stop and the matching state change. This prevents two
callers from starting the same services. A start installs the shutdown callback before publishing
`Starting`. Stop and rollback clear the lifetime and publish `Stopped` or `Failed` under that lock.
A restart can begin immediately. The old cancellation source is disposed outside the lock because
disposal can wait for a callback. Service calls, hooks and cancellation also run outside the lock.

A stop during `Starting` returns without touching the services. `HostToServiceWrapper` relies
on this when a parent abandons its wait for a child. The wrapper can request a stop immediately
and stop the child again when startup finishes, without draining a half-started service.

A run joins a start begun by `StartAsync`. Its own token and shutdown signals can cancel that
start or end the running host. If the start fails, its caller sees the failure and the run ends.
A second active `RunAsync` is refused. A direct stop marks and wakes the active run. That run
waits for the same stop and observes its failure. A late wake-up cannot stop a new lifetime.

Disposal blocks new starts and runs. It waits for startup through `OnStartedAsync`, or through
rollback and failure reporting. The report may need resources the application closes after
host disposal. A throwing cancellation callback cannot interrupt cleanup. Disposal then stops
the host or waits for the caller already stopping it, including `OnStoppedAsync`. Only a disposal
that began the stop propagates its failure. A later disposal can finish cleanup. Once disposal
finishes, `StopAsync` throws `ObjectDisposedException` and further disposals return.

A service or a lifecycle hook must never wait for the disposal of its own host. The disposal
waits for the start or stop that runs it, so neither could finish. Either can request shutdown
through `IHostContext.Shutdown()`.

## Shutdown signals

`RunAsync` owns the process's shutdown signals for the duration of the run. It registers SIGINT,
SIGQUIT and SIGTERM through `PosixSignalRegistration`, cancels each signal's default action, and
requests the run's shutdown instead by cancelling a token linked to the caller's. A signal therefore
takes the caller's cancellation path: before the host has started it cancels the start, and
afterward it drains the host within `ShutdownTimeout`. `RunAsync` then returns, and the process
exits when its entry point does. A platform that delivers no such signal, such as a browser,
registers none, and `StartAsync` alone registers none: a nested host and a test host
never compete with the outer run for them. Each run registers afresh and removes its handlers when it
ends. `ShutdownTimeout` should stay below the platform's grace period between SIGTERM and SIGKILL
(30 seconds by default on Kubernetes).

A run inside an `AppEnvironmentScope` (Core, 2026-10-29) registers on the scope's `Shutdown` token.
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
child drain.

Nesting is lifecycle composition, not process-policy composition. The wrapper calls only the
child's `StartAsync` and `StopAsync`, so a nested host never registers the process's shutdown
signals; only the outer host's direct `RunAsync` owns them. Child startup and stop failures flow
through the wrapper and fault the parent's complete run.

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

Hosting depends on Core and ships in the base `Assimalign.Cohesion.App` framework.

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

## Development files

In `Local`, each participating host can publish files for developer tools. Build configuration
does not affect this decision. The host reads `Cohesion:DevelopmentFiles` once at build time.
Only Boolean `false` opts out. A missing user profile or an empty collection produces no folder.

The [DevelopmentFiles module](../shared/DevelopmentFiles) supplies the publisher, manifest,
directory reader and common JSON rules as shared source. Each host owns its file formats
and links them with its IDE tool. The generic host has no publication policy or resource
dependencies. Each runtime owns its sequence counter, per-host lock, messages and event source.

A host reserves `<pid>-<application>.<host>[.<sequence>]` under `~/.cohesion/run/`. For this
name the publisher takes the first 64 characters of the entry assembly name and replaces
characters outside `[A-Za-z0-9._-]` with underscores. The manifest keeps the full name.
The first publisher of each kind omits the sequence. Independent counters let hosts in the
same process start and stop separately, as in this example.

```
~/.cohesion/run/
  48213-BookStore.web/
    web.json
    manifest.json
  48213-BookStore.database/
    database.json
    manifest.json
  48213-BookStore.database.1/
    database.json
    manifest.json
```

The [manifest](../../../../assets/schemas/development.manifest.schema.json) identifies the
process by PID and UTC start time and records the application, host, optional environment
and Cohesion version, and up to 16 distinct file names in publication order. Names contain
1–64 lowercase ASCII letters, digits, dots or hyphens. A leading dot and `manifest.json`
are reserved. The manifest is limited to 64 KiB and each listed file to 1 MiB. Invalid
names or an oversized set fail the whole publication. Each JSON document carries its own
`"schema": 1`. Readers reject malformed UTF-8, duplicate properties, unsupported versions
and known strings over 512 characters. They ignore unknown properties.

The manifest determines when a folder becomes visible to readers.

```mermaid
sequenceDiagram
    participant Host as Local host
    participant Folder as Host folder
    participant Tool as IDE tool
    Host->>Folder: Flush and move each named file
    alt Publisher commits first
        Host->>Folder: Move manifest.json into place
        Tool->>Folder: Read manifest and check process
        Tool->>Folder: Read a listed file
        Host->>Folder: Delete manifest.json on stop
    else Stop begins first
        Host->>Folder: Discard temporary manifest
    end
    Host->>Folder: Delete named files and folder
```

After startup the publisher validates the set, prepares the root, sweeps stale folders and
prepares its own folder. It refuses linked directories. Unix directories use `0700` and
files `0600`. For each file it creates a unique temporary file in the destination folder,
flushes to disk and moves it atomically. The final move of `manifest.json` takes the same
lock as stop. If stop won, the publisher cleans up without exposing a manifest. Otherwise
stop removes the manifest first, the files the host published next, then the folder. A
missing folder is harmless. File-system failures produce host diagnostics and leave the
application running.

The sweep considers only unlinked directories beginning with a positive PID and a hyphen.
A dead PID suffices even if the writer crashed before committing. For a live PID, the
manifest must name the same PID and its UTC start time must differ by more than two
seconds. The tolerance accounts for differences in observed boot time on Linux. Uncertain
ownership leaves the folder in place. Cleanup deletes every entry directly inside the folder
that is neither a directory nor a link, then tries to remove the empty folder. Unlinking a
FIFO or a socket never opens it, so no native file-type check is needed. Cleanup skips links,
nested directories and files in the root, and a folder that still holds one stays.

IDE tools read a bounded, privately writable manifest, check liveness and read only a listed
file. Both reads reject links and group or other write access on Unix. A concurrent shutdown
can remove a file between reads, so the tool skips incomplete folders and retries on a later scan.
See [Web.Hosting](../../../../resources/Web/Assimalign.Cohesion.Web.Hosting/docs/DESIGN.md#development-files)
and [Database.Hosting](../../../../resources/Database/Assimalign.Cohesion.Database.Hosting/docs/DESIGN.md#development-files)
for the host-specific snapshots.

## Startup-hook rejection (Phase 29)

A failure in `OnStartingAsync` consumes no service lifecycle work. The host resets
its run signal and marks the attempt failed, but does not call service `StopAsync`
for an attempt that never reached service startup. This lets area hosts enforce
terminal lifecycle rules without stopping the prior run's services a second time.
Once the hook succeeds, rollback stops services in reverse order
on lifecycle/startup failure. The generic host retains its supported restart behavior.
