# Assimalign.Cohesion.Storage.ResourceModel Design

## Design intent

Storage.ResourceModel defines the portable state for a volume whose lifetime can outlast the
workloads that mount it.

## Family map

The Storage provider references Storage.ResourceModel, which depends on Fabric.ResourceModel.
The diagram shows the contract references within this family.

```mermaid
flowchart LR
    Area["Assimalign.Cohesion.Storage.ResourceProvider"] --> Model["Assimalign.Cohesion.Storage.ResourceModel"]
    Model --> FabricModel["Assimalign.Cohesion.Fabric.ResourceModel"]
```

## Decisions

- Capacity on the wire is a byte count. Workload mounts address volumes through a structural
  `$ref`.
- `VolumeAccessMode` is declared in `Assimalign.Cohesion.Storage.ResourceModel` alongside the wire spec.

## AOT posture

`StorageJsonContext` uses source-generated serialization with camelCase property names, string
enums, and unknown-member rejection.
