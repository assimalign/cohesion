# Assimalign.Cohesion.Storage Design

## Design intent

The portable core of storage: how much, and who may mount it. A platform provisions it natively
(a PersistentVolumeClaim) or emulates it (a directory under the content root in process).
This project owns the AppHost vocabulary for declaring a volume and choosing its reclaim policy.
[Storage.ResourceModel](../../Assimalign.Cohesion.Storage.ResourceModel/docs/DESIGN.md) holds the
portable volume spec.

## Dependency direction

The diagram shows Storage and Workloads reaching Fabric independently. Storage also references
its resource model, which references Fabric.ResourceModel. An AppHost mount uses Fabric's
`VolumeResource` handle, and the workload spec points to the volume by `$ref`.

```mermaid
flowchart LR
    Storage["Assimalign.Cohesion.Storage"] --> Fabric["Fabric"]
    Storage --> Model["Storage.ResourceModel"] --> Root["Fabric.ResourceModel"]
    Workloads["Assimalign.Cohesion.Workloads"] --> Programs["Fabric.Programs"] --> Fabric
    Workloads -.->|"COHFAB001 ✗"| Storage
```

The dotted edge is the reference COHFAB001 rejects (rule F4).

## Decisions

- **Capacity is a number of bytes on the wire.** `VolumeSpec` uses a primitive byte count.
  At the declaration line, `ByteSize` validates a unit-bearing literal. Storage classes,
  snapshots, and backup can be added as platform options or later portable fields.
- **One access mode.** `VolumeAccessMode` uses the Storage.ResourceModel namespace.
  AppHost declarations and the wire spec use the same enum.
- **One import for the typed section.** `StorageSection`, `VolumeDeclaration`, `Volume`,
  `VolumeReclaim`, and `StoragePermissions` use `Assimalign.Cohesion.Fabric.Providers`. AppHosts
  discover `Storage` through the Providers import. The wire contract keeps the assembly
  namespace under the
  [namespace rule](../../../../.claude/rules/general-rules.md#every-project-pins-its-rootnamespace-and-code-declares-it).
  The section, declaration, handle, and permission group are concrete so that the verb,
  target-typed initializer, and named permissions stay typed. This is the declaration exception
  to interface-first. Storage composition uses the public, IntelliSense-hidden Fabric
  `IFabricApplicationResourceCollection` and `DeclarationCallback` APIs for provider authors.
- **Two ways to supply a volume.** `AddVolume(name, declaration)` uses a `VolumeDeclaration`
  object. `AddVolume(name, size, configure)` takes the `ByteSize` first and allows an optional
  synchronous callback. Both return a `Volume`. The compiler refuses a missing required size
  or an incompatible value type. The declaration line refuses invalid size literals, null
  size or declaration objects, repeated writes, and duplicate names in the same resource collection.

## Non-goals

No platform code, no database or object storage (those are service providers, not fabric).
