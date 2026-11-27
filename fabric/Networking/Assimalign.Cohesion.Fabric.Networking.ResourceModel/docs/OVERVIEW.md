# Assimalign.Cohesion.Fabric.Networking.ResourceModel

`ExposureSpec` names a target workload, a port, and who can reach it.
`NetworkingResourceTypes` supplies the area's resource type ids. `NetworkingJsonContext`
reads and writes the portable exposure spec.

The project references Fabric.ResourceModel. The [Networking provider](../../Assimalign.Cohesion.Fabric.Networking.ResourceProvider/docs/OVERVIEW.md)
owns the AppHost declarations and visibility enum. See [DESIGN.md](DESIGN.md).
