# Fabric Resource Manager Hosting InProcess Design

## Composition

`InProcessHost.Create` constructs the platform and a resource manager for a single tenant. It
sets the tenant and platform before calling the caller's builder callback, which registers area
providers and resource types. The AppHost supplies the generated program entries by project path.
The runnable AppHost and Web fixtures also exercise the generated image runner and the archive build.
Volumes use the `.cohesion` directory under the AppHost's application base directory.

The parent has one fixed hosting service that owns the resource manager and the platform. It
starts the resource manager as a nested host. The runner starts the parent on the first
submission and serializes startup for concurrent submissions. On stop the parent cancels runner
submissions, stops the resource manager, and disposes the platform. The platform signals its program scopes in reverse
start order. This is how each program participates in the parent's lifetime. Reconciles change the
platform's task registry while the shared host's service collection stays fixed.

The platform allows each task ten seconds to drain. If a program exceeds its grace period and
is still running, the parent writes a warning to standard error and finishes stopping. A stopped
parent is terminal because it owns a disposed platform.

The resource-area DI composition pattern supplies the fixed service boundary and reverse shutdown
ordering here. This project has a single factory and a single lifetime service, so it composes
those objects directly without an area builder or a service container. The new exact-path
COHFAB003 allowance covers this composition root.

## Deployment reporting

The resource manager reconciles each resource once per deploy. The hosting adapter polls Pending
workload results for up to 30 seconds inside that call, so dependent resources receive the current
workload outputs in the same deployment. This leaves the platform's standalone reconciliation
behavior available to its other callers.

The runner deploys the application model as it receives it. The adapter tracks the `url` output
of each Ready workload by resource address. It clears the entry when a reconcile loses
readiness or no longer supplies a URL, and on completed release. During release it omits the
draining workload from the report. After the deploy finishes, the runner prints the revision,
every diagnostic, and each of the application's available workload URLs as
`<workload address> url <value>`.

An error diagnostic fails the submission and causes application startup to throw. The fixture
prints the error, disposes the parent, and returns exit code 1.

The Web provider's planned workload declares an HTTP port. TCP readiness lets it run with
this platform as written. The test runs the same AppHost method as the executable and checks
the actual HTTP response, port closure, and completion of the generated entry task.

This composition runs program workloads in a shared process with one instance per workload.
It provides no image execution, isolation, gateways, exposures or egress. Programs share static
state, and a process crash ends every embedded program.
