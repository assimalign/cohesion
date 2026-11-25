# Assimalign.Cohesion.Fabric.Hosting Design

## Build and execution

The concrete builder implements `IFabricApplicationBuilder`. It records declarations, tracks
references that need an Add verb, and validates application roles at build time. `Build` closes
registration and creates one service provider with build and scope validation and dynamic code
disabled. Hosting uses factory and instance registrations. The first build attempt closes the
builder even when validation fails.

`FabricApplication` derives from `Host<FabricApplicationContext>` and owns the provider through its
context. Disposal releases factory-owned services. `RunAsync(args)` validates the command line,
returns 2 for a usage mistake, and executes the selected command with the registered
`IFabricApplicationRunner`. When no runner is registered, it prints the resource descriptions captured by `Build` and
returns 0. Command execution ends when the runner returns.

## Dependencies

Assimalign.Cohesion.Fabric.Hosting also references the shared Assimalign.Cohesion.Hosting and
Assimalign.Cohesion.DependencyInjection libraries. The AppHost declaration projects expose
their contracts independently of the container.

## Open questions

- How should the application SDK register its runner without a line in the AppHost? One option
  is an SDK-generated builder façade whose `CreateBuilder` registers the runner factory before
  returning the builder. Another is a compile-time interceptor at the `CreateBuilder` call site.
  Both options avoid reflection.
- Should Fabric.Hosting be the only project under `fabric/` allowed to reference
  `Assimalign.Cohesion.Hosting` or `Assimalign.Cohesion.DependencyInjection`? This is a proposal.

## Family map

Authoring builds on Fabric. Programs and Hosting independently build on Authoring.

| Assembly | Role |
| --- | --- |
| Assimalign.Cohesion.Fabric | Wire and runtime contracts shared with providers and platforms |
| Assimalign.Cohesion.Fabric.Authoring | AppHost contracts, declarations, and authorization |
| Assimalign.Cohesion.Fabric.Programs | Project-backed declarations and workload hatches |
| Assimalign.Cohesion.Fabric.Hosting | AppHost composition and command execution |

The arrows show the family references.

```mermaid
flowchart LR
    Hosting["Fabric.Hosting"] --> Authoring["Fabric.Authoring"]
    Programs["Fabric.Programs"] --> Authoring
    Authoring --> Root["Assimalign.Cohesion.Fabric"]
```
