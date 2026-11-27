# Assimalign.Cohesion.Fabric.Storage.ResourceModel

`VolumeSpec` describes capacity and access mode. `StorageResourceTypes` supplies the volume
resource type id. `StorageJsonContext` reads and writes the portable volume spec.

The project references Fabric.ResourceModel. The [Storage provider](../../Assimalign.Cohesion.Fabric.Storage.ResourceProvider/docs/OVERVIEW.md)
owns the AppHost declarations and access mode enum. See [DESIGN.md](DESIGN.md).
