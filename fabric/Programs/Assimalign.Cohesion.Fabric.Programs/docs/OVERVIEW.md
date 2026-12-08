# Assimalign.Cohesion.Fabric.Programs

> **Status, 2026-12-07.** Parts of this document describe the removed AppHost surface. The code they describe is kept under `Compile Remove` as reference and is not built. `fabric/README.md` lists what ships.

Project-backed resources, tiers, and workload hatches for AppHosts. Programs also owns
program descriptors, privileges, placement classes, sizing, scale, and typed ports.
`ProgramSection` uses a project marker to select the source and offers both an initializer and a
synchronous callback. Program types share the `Assimalign.Cohesion.Fabric` namespace with the declarations they extend.

References Fabric. Fabric.Workloads, Fabric.Web and Fabric.ResourceManager.Web reference it. See the [fabric project map](../../../README.md).

See [DESIGN.md](DESIGN.md).
