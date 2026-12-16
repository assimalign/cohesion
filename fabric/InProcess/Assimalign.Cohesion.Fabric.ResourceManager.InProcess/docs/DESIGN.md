# Fabric Resource Manager InProcess Design

## Composition

The platform provides the workload and volume categories. The resource manager's existing platform
selection decides which model resources reach it. Callers register area providers, such as the Web
provider, alongside the platform. The platform holds no host or service container.
`Fabric.ResourceManager.Hosting.InProcess` owns the composition with a resource manager. The
platform tests also compose a resource manager directly.

The entry map is keyed by the exact project path that `Projects.<Name>.Path` supplies. The platform
calls each delegate once per run under an `AppEnvironmentScope`. The program's normal entry point
owns whatever host it builds. There are no alternate program builders, gateways, exposures or
egress providers.

The Web fixture exercises the repository's Web SDK source imports with project references to
the Web framework members it uses. This lets a solution build generate the bridge from the
current SDK source and use the same Web and kernel assemblies as the test process.

## Workloads

The plan comparison includes the project path, tier, one-shot behavior, readiness probe, port
names and protocols, mounts, setting definitions and resolved setting values. The resource's
metadata, replica count and declared port numbers are outside the comparison. An unchanged plan
retains its existing observation, including failure or successful one-shot exit. A replacement
signals shutdown, then starts on a reconcile after the old task ends. Unresolved settings return an
error on the resource and prevent startup.

Port numbers are assigned on IPv4 loopback. A reservation is held until its entry task starts. A
separate process can race the handoff for a port, because the program opens its own listener. An
HTTP readiness probe checks for a successful HTTP status. Without a probe, the platform waits
for every declared port to accept a TCP connection. A non-one-shot workload with UDP needs an
HTTP readiness probe, because UDP does not accept connections. A one-shot workload is ready
after a zero exit. When ready, a workload reports `host` and `port.<name>`. An HTTP endpoint named
`http` or `http-*` supplies `url`, with `http` taking precedence.

Each workload reconcile reports its current observation. The resource manager polls a pending result
with the same context, then records ready outputs before reconciling dependents (decided 2026-12-09).
A thrown entry point or unexpected return is reported as an error diagnostic.
Requests for multiple replicas get a warning and run one instance. Replica count does not scale
this platform. A workload with a published image and a program entry uses the entry. An image-only
workload fails. Programs share process privileges and static state. There is no
isolation, and one process crash ends all programs.

`Fabric.ResourceManager.Workloads` owns the public `WorkloadEnvironment.Create` mapping. Both local
and container providers can reference that project without depending on a host. The mapping takes
the network and mount assignments from the provider and uses `AppEnvironment.Variables` to spell
the scope's variables. Volume mounts use the workload's scope when looking up a local volume address.

## Release and disposal

Release signals the program and reports incomplete until its entry task ends. A reconcile during
an overdue drain reports a Failed result and a shutdown timeout diagnostic. The default timeout
is ten seconds per program. Disposal refuses further starts, requests shutdown in reverse start
order, and waits up to the remaining timeout for each program. Repeated disposal waits for the
same operation. A task that exceeds the timeout keeps its signaled shutdown token and can finish
after disposal returns. A later reconcile of a still-running task reports the timeout along with
the disposed-platform error. There is no mechanism for forcibly stopping a program inside the
shared process. After disposal, the parent warns if any program tasks are still running and
finishes stopping.

A volume is a directory under the supplied content root. Its name is stable for its full resource
address and is published as `name`. A program receives the absolute directory path for each mount.
Reconcile preserves directory contents. Release removes the directory recursively for `Delete`
and preserves it for `Retain`. Capacity and access mode are advisory in this platform. Platform
disposal stops programs and leaves volume reclamation to the volume provider.
