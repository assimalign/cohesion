# Assimalign.Cohesion.Hosting.Agent Design

## Family map

The App kernel carries the host and its agent. Core owns the runtime variable contract.

```mermaid
flowchart LR
    App["App kernel"] --> Hosting["Assimalign.Cohesion.Hosting"]
    App --> Agent["Assimalign.Cohesion.Hosting.Agent"]
    Hosting --> Agent
    Agent --> Core["Assimalign.Cohesion.Core"]
```

| Package | Role |
| --- | --- |
| `Assimalign.Cohesion.Hosting` | Captures the agent during host composition and invokes its connection seam during startup |
| `Assimalign.Cohesion.Hosting.Agent` | Reads and validates the runtime environment and exposes an immutable snapshot |
| `Assimalign.Cohesion.Core` | Supplies the contract names and scope-aware readers |

## Composition and validation

`KernelAgent.ReadEnvironment()` reads through `AppEnvironment`, which already isolates in-process
programs through `AppEnvironmentScope`. The endpoint is checked first. Its absence returns the
plain snapshot without looking up other contract values. A supplied endpoint must be a
well-formed absolute URI, and the resource identifier must be present and nonblank. The agent
preserves the resource identifier supplied by the platform. The environment name uses Core's
normal fallback.

`HostContext` takes the snapshot at construction, while the program's scope is available.
Hosting services can consume the read-only interface from the context they already receive.
The agent depends on Core alone, so the contract can flow into Hosting through a normal
project reference and stay available in NativeAOT builds.

Malformed configuration throws `InvalidOperationException` during composition. The message names
the invalid or missing variable so the source of the launch error is identifiable.

## Startup

The common startup path invokes `IControlPlaneConnection.BeginConnect` through the agent for
managed programs. The default completes synchronously without network or file I/O. The
ResourceManager stage supplies the transport and its lifetime.
