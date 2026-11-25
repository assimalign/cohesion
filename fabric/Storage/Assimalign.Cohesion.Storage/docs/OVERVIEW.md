# Assimalign.Cohesion.Storage

The AppHost surface for `Cohesion.Storage/volumes`. The [resource model](../../Assimalign.Cohesion.Storage.ResourceModel/docs/OVERVIEW.md)
holds the portable volume spec, access mode, and JSON context.

## AppHost authoring

`StorageSection.AddVolume` takes a `VolumeDeclaration` object or a `ByteSize` and an optional
synchronous callback. It returns a `Volume` handle. `VolumeReclaim` supplies the declaration's
reclaim policy and `Permissions.Storage` supplies named volume permissions. The authoring
types and extensions use the builder's `Assimalign.Cohesion.Fabric.Providers` namespace.

The compiler requires a size in an initializer or in the callback overload's arguments.
The authoring call checks capacity literals and declaration rules. One `VolumeAccessMode`
enum is shared by declarations and the spec.
The concrete declaration supports a target-typed initializer. The section uses Authoring's
public, IntelliSense-hidden declaration hooks for provider authors.

References Fabric.Authoring and Storage.ResourceModel. See [DESIGN.md](DESIGN.md).
