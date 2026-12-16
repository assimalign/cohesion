# Fabric Resource Manager Hosting InProcess Design

## Composition

`InProcessHost.Create` constructs the platform and a resource manager for a single tenant. It
sets the tenant, platform and a 30-second per-resource readiness timeout before calling the caller's
builder callback (decided 2026-12-09). The callback can override the timeout and register area providers
and resource types. The AppHost supplies the generated program entries by project path.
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

## HTTP deployment

The resource manager builder callback can enable `UseHttp`. An AppHost can start the in-process
host and pass `ResourceManagerClient.Create(endpoint, tenant).AsRunner()` to its application builder.
The hosting tests deploy the fixture this way and verify its program responds on its own endpoint.

## Deployment reporting

The resource manager polls pending resources so dependents can read ready outputs within the same
deployment. The hosting adapter tracks each ready workload's `url` by resource address. It removes
the entry when a reconcile loses readiness, the workload stops supplying a URL, or release begins
draining the workload.

The runner starts the parent and links the parent's shutdown token to the submission. It calls the
runner from `ResourceManagerHost.AsRunner()` to deploy the model and report the revision and diagnostics.
After a successful submission, it prints each available workload URL in the model's scope as `<workload address> url <value>`.
An error diagnostic causes application startup to throw. The fixture prints the error, disposes the
parent, and returns exit code 1.

The Web provider's planned workload declares an HTTP port. TCP readiness lets it run with
this platform as written. The test runs the same AppHost method as the executable and checks
the actual HTTP response, port closure, and completion of the generated entry task.

This composition runs program workloads in a shared process with one instance per workload.
It provides no image execution, isolation, gateways, exposures or egress. Programs share static
state, and a process crash ends every embedded program.
