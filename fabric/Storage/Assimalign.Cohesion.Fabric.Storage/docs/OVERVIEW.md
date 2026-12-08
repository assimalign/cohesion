# Assimalign.Cohesion.Fabric.Storage

A `VolumeResource` represents the desired state of a volume that workloads can mount. Its
`VolumeResourceProperties` describe capacity, access mode, and reclaim policy. The volume writes itself to a resource
model document and reads itself back; add it to a `ResourceModelSerializerContext` with `Add<VolumeResource>()`.
`VolumeResourceDefinition` checks the properties when the model is admitted, and lets a change through the API replace
the capacity.

Declare a volume through the `Storage` extension property on a resource model builder; the application builder is
one. The callback runs when the model builds. The model types are in the
`Assimalign.Cohesion.Fabric.Storage.ResourceModel` namespace.

```csharp
builder.Storage.AddVolume("orders-data", "10Gi", (context, volume) =>
{
    volume.Properties.Reclaim = VolumeReclaim.Retain;
});
```

The size is a `VolumeSize`: `new VolumeSize(bytes)`, or a string such as `10Gi`. Use the overload that takes a function over
`IResourceModelContext` when the volume itself is created from another resource in the model.

Name the volume from anywhere with `ResourceId.GetStorageVolumeId("orders-data")`. Its category is
`ResourceCategory.StorageVolume`.
