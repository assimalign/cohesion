# Assimalign.Cohesion.Fabric.Storage.ResourceProvider Design

## Design intent

The portable core of storage: how much, and who may mount it. A platform provisions it natively
(a PersistentVolumeClaim) or emulates it (a directory under the content root in process).
This project owns the AppHost vocabulary for declaring a volume and choosing its reclaim policy.
[Fabric.Storage.ResourceModel](../../Assimalign.Cohesion.Fabric.Storage.ResourceModel/docs/DESIGN.md) holds the
portable volume spec.

## Family map

The diagram shows Storage and Workloads reaching Fabric independently. Storage also references
its resource model, which references Fabric.ResourceModel. An AppHost mount uses Fabric's
`VolumeResource` handle, and the workload spec points to the volume by `$ref`.

```mermaid
flowchart LR
    Storage["Assimalign.Cohesion.Fabric.Storage.ResourceProvider"] --> Fabric["Fabric"]
    Storage --> Model["Fabric.Storage.ResourceModel"] --> Root["Fabric.ResourceModel"]
    Workloads["Assimalign.Cohesion.Fabric.Workloads.ResourceProvider"] --> Programs["Fabric.Programs"] --> Fabric
    Workloads -.->|"COHFAB001 ✗"| Storage
```

The dotted edge is the reference COHFAB001 rejects (rule F4).

| Assembly | Role |
| --- | --- |
| Assimalign.Cohesion.Fabric.Storage.ResourceProvider | AppHost volume declarations, handles, and permissions |
| Assimalign.Cohesion.Fabric.Storage.ResourceModel | Portable volume spec and JSON contract |
| Assimalign.Cohesion.Fabric | Shared declarations and the volume handle contract |
| Assimalign.Cohesion.Fabric.ResourceModel | Shared wire and runtime contracts |

## Decisions

- **Capacity is a number of bytes on the wire.** `VolumeSpec` uses a primitive byte count.
  At the declaration line, `ByteSize` validates a unit-bearing literal. Storage classes,
  snapshots, and backup can be added as platform options or later portable fields.
- **Access mode at the emit boundary.** The provider owns the AppHost `VolumeAccessMode` and
  Fabric.Storage.ResourceModel owns the stored `VolumeAccessMode`. The emit stage will call
  `StorageVolumeAccessModeMapping.ToStored` when it produces `VolumeSpec`.
  The stored access mode strings are `ReadWriteOnce` and `ReadWriteMany`.
- **One import for the typed section.** `StorageSection`, `VolumeDeclaration`, `Volume`,
  `VolumeReclaim`, and `StorageAuthorizationExtensions` use `Assimalign.Cohesion.Fabric.Providers`.
  AppHosts discover `Storage` through the Providers import. The wire contract keeps the assembly
  namespace under the
  [namespace rule](../../../../.claude/rules/general-rules.md#every-project-pins-its-rootnamespace-and-code-declares-it).
  The section, declaration, and handle are concrete so that the verb and target-typed initializer
  stay typed. This is the declaration exception to interface-first. Storage composition uses the
  `IFabricApplicationResourceCollection.Declare` and `DeclarationCallback` APIs for provider
  authors. A provider exposing a generic typed resource section uses `CreateResourceSection`.
  Platform validation can convert a declared size with `ByteSizeConversions.ToBytes`.
- **Two ways to supply a volume.** `AddVolume(name, declaration)` uses a `VolumeDeclaration`
  object. `AddVolume(name, size, configure)` takes the `ByteSize` first and allows an optional
  synchronous callback. Both return a `Volume`. The compiler refuses a missing required size
  or an incompatible value type. The declaration line refuses invalid size literals, null
  size or declaration objects, repeated writes, and duplicate names in the same resource collection.

`StorageAuthorizationExtensions` adds `Permission.StorageRead`, `Permission.StoragePause`, and
`Permission.StorageResume` using `Permission.Create` with the volume resource type. Pause and resume
pass `isSensitive: true`.

## Non-goals

No platform code, no database or object storage (those are service providers, not fabric).
