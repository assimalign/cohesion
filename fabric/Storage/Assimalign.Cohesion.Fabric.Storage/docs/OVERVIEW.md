# Assimalign.Cohesion.Fabric.Storage

A `VolumeResource` represents the desired state of a volume that workloads can mount. Its
`VolumeSpec` describes capacity, access mode, and reclaim policy. `StorageJsonContext` can read
and write the spec.

Reference `Assimalign.Cohesion.Fabric.Storage.Application` to declare a volume through the
`Storage` extension property on a resource model builder. The callback runs when the model builds.

```csharp
builder.Model.Storage.AddVolume("orders-data", "10Gi", volume =>
{
    volume.Reclaim = VolumeReclaim.Retain;
});
```

Use the callback overload that receives `IResourceModelContext` when the volume depends on
another resource in the model.
