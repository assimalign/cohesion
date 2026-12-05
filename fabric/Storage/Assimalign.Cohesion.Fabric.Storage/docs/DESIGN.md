# Storage resource model design

`VolumeResource` derives from Fabric's `Resource`. Its category is `Cohesion.Storage/volumes`
and its `VolumeSpec` supplies capacity in bytes, the access mode, and the reclaim policy. A
declaration or binding can reference the volume by `VolumeResource.GetId(name)`.

`StorageJsonContext` provides source-generated serialization for the spec with camelCase
properties, string enums, and unknown-member rejection. Specs that omit access mode and reclaim
policy default to `ReadWriteOnce` and `Delete`.
