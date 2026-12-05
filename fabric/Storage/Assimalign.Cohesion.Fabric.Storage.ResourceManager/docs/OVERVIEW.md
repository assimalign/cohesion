# Assimalign.Cohesion.Fabric.Storage.ResourceProvider

`VolumeResourceProvider` is the base class for a platform that provisions volumes through
ResourceManager. Implement the typed `PlanAsync` and the provider's `ReconcileAsync` and
`ReleaseAsync` methods, then register the provider with ResourceManager.

The project references Fabric.ResourceManager and the [portable Storage model](../../Assimalign.Cohesion.Fabric.Storage/docs/OVERVIEW.md).
