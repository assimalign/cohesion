# Fabric Resource Manager InProcess

The `inprocess` platform runs Fabric program workloads inside its caller's process. It takes
a map of project paths to program entry points and a content root for local volumes. A project
that references a Cohesion Web program's assembly can use the generated `Projects.Programs` map.

Each workload receives its own loopback endpoints and configuration through the Cohesion runtime
environment. The program runs its normal entry point even when it also carries a published image.
The resource manager polls pending workloads and records their outputs when they become ready.
The caller provides the resource manager and disposes the platform when it is done.

The platform runs one instance per workload. Programs share static state and process privileges.
There is no isolation, and a process crash ends every program. Workloads declared from images
are refused. Gateways, exposures and egress are outside this platform.
