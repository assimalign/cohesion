# Assimalign.Cohesion.Networking.ResourceModel Design

## Design intent

Networking.ResourceModel defines portable exposure intent. A platform can realize that intent
using its own routing and publication mechanisms.

## Family map

The Networking AppHost project references Networking.ResourceModel, which depends on Fabric.ResourceModel.
The diagram shows the contract references within this family.

```mermaid
flowchart LR
    Area["Assimalign.Cohesion.Networking"] --> Model["Assimalign.Cohesion.Networking.ResourceModel"]
    Model --> FabricModel["Assimalign.Cohesion.Fabric.ResourceModel"]
```

## Decisions

- The exposure target is a structural `$ref`. Networking and Workloads remain independent.
- `ExposureVisibility` is a file-level namespace exception. It stays in
  `Assimalign.Cohesion.Fabric.Providers` so AppHosts can continue to write
  `ExposureVisibility.Public` with the shared Providers import.

## AOT posture

`NetworkingJsonContext` uses source-generated serialization with camelCase property names, string
enums, and unknown-member rejection.
