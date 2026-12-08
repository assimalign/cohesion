# Storage provider design

Storage volumes preserve data beyond the lifetime of the workloads that mount them. A model
entry carries a `VolumeResource` with its `VolumeResourceProperties`. Fabric records binding prerequisites
in the resource model and ResourceManager can use those prerequisites to order deployment.

`VolumeResourceProvider` advertises `ResourceCategory.StorageVolume` and adapts the generic
planning call to a typed `VolumeResource`. It refuses a resource that is not a volume with an
`ArgumentException`. A platform derives from the base provider and implements planning,
reconciliation, and release. It determines how to honor the desired capacity, access mode, and
reclaim policy on that platform.

The AppHost side of Storage, the `Storage` section of a model builder and `VolumeSize`, lives in
Fabric.Storage. This project holds nothing an AppHost references.
