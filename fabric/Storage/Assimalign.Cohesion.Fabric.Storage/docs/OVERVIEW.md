# Assimalign.Cohesion.Fabric.Storage

A `VolumeResource` represents the desired state of a volume that workloads can mount. Its
`VolumeResourceProperties` describe capacity, access mode, and reclaim policy. The volume writes itself to a resource
model document and reads itself back; add it to a `ResourceModelSerializerContext` with `Add<VolumeResource>()`.
`VolumeResourceDefinition` checks the properties when the model is admitted, and lets a change through the API replace
the capacity.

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
