# Assimalign.Cohesion.Storage

The Storage fabric area: `Cohesion.Storage/volumes`, storage that outlives the workloads that
mount it. `VolumeSpec` holds a capacity and a `VolumeAccessMode`; a workload mounts a volume
through a `$ref`. `StorageJsonContext` is its source-generated JSON contract.

## AppHost authoring

`StorageSection.AddVolume` takes a `VolumeDeclaration` object or a `ByteSize` and an optional
synchronous callback. It returns a `Volume` handle. `VolumeReclaim` supplies the declaration's
reclaim policy and `Permissions.Storage` supplies named volume permissions. The authoring
types and extensions use the builder's `Assimalign.Cohesion.Fabric.Providers` namespace.

The compiler requires a size in an initializer or in the callback overload's arguments.
The authoring call checks capacity literals and declaration rules. One `VolumeAccessMode`
enum is shared by declarations and the spec.
The concrete declaration supports a target-typed initializer. The section uses the root's
public, IntelliSense-hidden declaration hooks for provider authors.

References only the fabric root. See [DESIGN.md](DESIGN.md).
