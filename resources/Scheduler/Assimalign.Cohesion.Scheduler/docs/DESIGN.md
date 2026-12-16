# Assimalign.Cohesion.Scheduler Design

## Contract seam

ISchedulerApplicationBuilder owns two independent registries: declared jobs and schedule providers. AddJob only declares work and is intentionally dormant. Cron and Timer builder verbs create their internal IScheduleProvider implementations and bind an already-declared job. Hosting validates those bindings during Build so a schedule cannot silently capture an undeclared job instance.

ISchedulerApplicationContext exposes immutable job and provider snapshots. Hosting depends on those root contracts and never needs a feature-package reference.

## Occurrences and shutdown

Each `ISchedule.RunAsync` loop uses its own trigger to determine when an occurrence is due. The host runs these loops concurrently, so occurrences on different schedules have no guaranteed relative order.

`Schedule<TContext>` tracks schedule identity, status, and the last and next occurrence times. Within an occurrence, it checks each job's state and the provider's enablement setting, then awaits each enabled job in binding order.

The scheduling token cancels pending waits and prevents new occurrences. An active occurrence drains without that token. The host's shutdown grace period bounds how long `StopAsync` waits.

Provider implementations are internal to trigger packages. IScheduleProvider is the public behavior seam for schedule discovery and per-schedule job enablement.

## Deferred behavior

Retries, misfire policies, durable history, leader election, and distributed worker ownership are not implemented.

## AOT posture

Runtime composition uses explicit registrations and immutable snapshots. It does not scan for jobs or activate them through reflection.

`JobId` and `ScheduleId` come from `CohesionValueType` items. Their generated sources live only in
the intermediate code-generation directory; the former checked-in copies are obsolete. The
generator supplies readonly Ulid wrappers, parsing and formatting interfaces, and JSON converters
that support dictionary keys. See the [generator contract](../../../../docs/build/MSBUILD_COHESION_PROPS.md#value-types).

## Hosting-free application contract (O34)

The root contracts are hosting-free (O34): `ISchedulerApplication` exposes `Context`, `StartAsync`, and `StopAsync`; `ISchedulerApplicationContext` exposes `ContentRootPath` plus the immutable `Jobs` and `ScheduleProviders` snapshots. `ISchedulerApplicationBuilder` owns area declarations and `Build()`. The root and feature packages reference no `Assimalign.Cohesion.Hosting*` library; COHRES004 enforces the boundary.

`SchedulerApplication.CreateBuilder(args)` returns the public concrete `SchedulerApplicationBuilder`; its `Build()` returns the public `SchedulerApplication : Host<SchedulerApplicationContext>`. The public `SchedulerApplicationContext` implements `ISchedulerApplicationContext`, reading `ContentRootPath` from the host environment. The application explicitly forwards the root lifecycle contract to `IHost`, and consumers use the concrete application for `RunAsync` and `await using`. Runtime options and supporting services remain internal.

Background-work registration (`AddService`) is available only on the concrete Hosting builder.
