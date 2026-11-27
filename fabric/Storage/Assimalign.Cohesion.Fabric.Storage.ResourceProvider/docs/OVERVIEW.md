# Assimalign.Cohesion.Fabric.Storage.ResourceProvider

The AppHost surface for `Cohesion.Storage/volumes`. The [resource model](../../Assimalign.Cohesion.Fabric.Storage.ResourceModel/docs/OVERVIEW.md)
holds the portable volume spec, access mode, and JSON context.

## AppHost declarations

`StorageSection.AddVolume` takes a `VolumeDeclaration` object or a `ByteSize` and an optional
synchronous callback. It returns a `Volume` handle. `VolumeReclaim` supplies the declaration's
reclaim policy and static members such as `Permission.StorageRead` supply named volume permissions.
The declaration types and extensions use the builder's `Assimalign.Cohesion.Fabric.Providers` namespace.

The compiler requires a size in an initializer or in the callback overload's arguments.
The declaration call checks capacity literals and declaration rules. The provider owns the
AppHost `VolumeAccessMode`. Fabric.Storage.ResourceModel owns the stored access mode.
The concrete declaration supports a target-typed initializer. The section uses Fabric's
public, IntelliSense-hidden declaration hooks for provider authors.

References Fabric and Fabric.Storage.ResourceModel. See [DESIGN.md](DESIGN.md).
