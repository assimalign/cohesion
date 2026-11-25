# Hosting

`Assimalign.Cohesion.Hosting` is Cohesion's dependency-light host lifecycle package. It owns host
construction, service startup and shutdown, restartable run state, and the complete run:
`RunAsync` starts the host, waits for a shutdown request or signal, and drains it. It depends on
`Assimalign.Cohesion.Core` and `Assimalign.Cohesion.Hosting.Agent`.

The base `Assimalign.Cohesion.App` framework includes this package.

While `RunAsync` runs, the process's shutdown signals (SIGINT, SIGQUIT and SIGTERM) request a
graceful shutdown instead of ending the process, exactly as cancelling its token does. A platform's
stop, such as Kubernetes' SIGTERM, therefore drains the host within `ShutdownTimeout`, and
`RunAsync` returns. A direct `StopAsync` and the active `RunAsync` join the same stop operation and
observe the same stop failure.

Any `IHost` can be nested through `AsService()`. The parent starts the child with `StartAsync`, so a
nested host handles no signals: the outer run owns them. The parent awaits the child's `StartAsync`
readiness boundary, passes its remaining startup and shutdown budgets through the service adapter,
and stops nested hosts in reverse registration order. Child startup and drain failures therefore
surface from the parent's complete `RunAsync` task.
