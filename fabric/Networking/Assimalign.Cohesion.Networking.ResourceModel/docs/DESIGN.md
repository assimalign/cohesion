# Assimalign.Cohesion.Networking.ResourceModel Design

## Design intent

Networking.ResourceModel defines portable exposure intent. A platform can realize that intent
using its own routing and publication mechanisms.

## Family map

The Networking provider references Networking.ResourceModel, which depends on Fabric.ResourceModel.
The diagram shows the contract references within this family.

```mermaid
flowchart LR
    Area["Assimalign.Cohesion.Networking.ResourceProvider"] --> Model["Assimalign.Cohesion.Networking.ResourceModel"]
    Model --> FabricModel["Assimalign.Cohesion.Fabric.ResourceModel"]
```

## Decisions

- The exposure target is a structural `$ref`. Networking and Workloads remain independent.
- `ExposureVisibility` is declared in `Assimalign.Cohesion.Networking.ResourceModel` alongside the wire spec.

## AOT posture

`NetworkingJsonContext` uses source-generated serialization with camelCase property names, string
enums, and unknown-member rejection.
