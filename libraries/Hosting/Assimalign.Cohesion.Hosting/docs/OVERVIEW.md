# Assimalign.Cohesion.Hosting

## Summary

Defines Cohesion's plain host abstraction, lifecycle coordinator, host context and environment,
service contracts, execution base classes, and the complete run.

## Package boundary

- The one direct Cohesion dependency is `Assimalign.Cohesion.Core`.
- The process's shutdown signals are handled only while `RunAsync` runs.
- No health contributor, health status, or health-report ownership.
- No dependency-injection, configuration, logging, or HTTP dependency.
- NativeAOT-compatible and reflection-free.

Web and Database link the internal [development files module](DESIGN.md#development-files)
to publish Local startup information for IDE tools. A plain host writes no development files.

## Primary responsibilities

- `Host<TContext>` starts, stops, and tracks hosted services.
- `HostContext` and `IHostEnvironment` carry host-local runtime state.
- `BackgroundService` hosts asynchronous work on the thread pool.
- `DedicatedThreadService` hosts synchronous blocking work on a dedicated background thread.
- `IHost.Run()` / `IHost.RunAsync()` execute a complete lifetime: start, wait for a shutdown
  request or signal, and drain.
- `IHost.AsService()` adapts any host into an `IHostService` for nested composition; a nested host
  handles no signals.
- `IHostContext.WaitForShutdownAsync()` observes a shutdown request or terminal transition without
  polling.

## The complete run

`RunAsync` starts the host or joins a host that `StartAsync` is starting or has started.
It starts no service twice. A second active run is refused.

`StartAsync` alone registers no process signals. While `RunAsync` is active, cancelling its
token or sending SIGINT, SIGQUIT or SIGTERM requests shutdown. That request cancels startup
or drains a running host within `ShutdownTimeout`. This also works when `StartAsync` finished
before the run began.

If another caller starts the stop, the run waits for it and observes the same failure.
See [Concurrent lifecycle calls](DESIGN.md#concurrent-lifecycle-calls) for the rules during
startup, shutdown and disposal.

## Key types

- `IHost`, `IHostBuilder`, `IHostContext`, `IHostEnvironment`
- `IHostService`, `IHostLifecycleService`
- `Host<TContext>`, `HostContext`, `HostEnvironment`, `HostOptions<TContext>`
- `BackgroundService`, `DedicatedThreadService`
- `HostState`, `HostException`, `HostStartupException`

The base `Assimalign.Cohesion.App` framework includes this package.
