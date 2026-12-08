# Storage provider design

Storage volumes preserve data beyond the lifetime of the workloads that mount them. A model
entry carries a `VolumeResource` with its `VolumeResourceProperties`. Fabric records binding prerequisites
in the resource model and ResourceManager can use those prerequisites to order deployment.

`VolumeResourceProvider` advertises `StorageResourceTypes.Volumes` and adapts the generic
planning call to a typed `VolumeResource`. A platform derives from the base provider and
implements planning, reconciliation, and release. It determines how to honor the desired
capacity, access mode, and reclaim policy on that platform.

`Assimalign.Cohesion.Fabric.Storage.Application` provides AppHost declarations and names for
Storage permissions. `StoragePermissions` exposes the operation names as strings for Identity
roles. The applicable runtime authorization policy governs access to those operations.
