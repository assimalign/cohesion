# Assimalign.Cohesion.Fabric.Programs

Project-backed programs, workload hatches, and program resource handles for AppHosts.
`ProgramSection` uses a project marker to select the source and offers both an initializer and a
synchronous callback. Its platform, provider, and area callers share the AppHost namespace.

References Fabric.Authoring.

See [DESIGN.md](DESIGN.md).
