# Assimalign.Cohesion.Fabric.Networking

Use `IResourceModelBuilder.Networking` to declare gateways, exposures, egress gateways, and
egress rules. Each resource has a constructor that takes its name and a `Properties` object with
settable members:

```csharp
builder.Networking.AddGateway("shared", new Dictionary<string, GatewayListener>
{
    ["https"] = new() { Port = 443, Host = new ResourceValue<string>.Literal("*.example.com") },
});
builder.Networking.AddExposure(context => new ExposureResource("route")
{
    Properties = { Target = api.Id, Ports = { "http" }, Gateway = gateway, Path = "/shop" },
});
```

An exposure records its target and any local gateway as prerequisites. An egress rule records
its source and any local egress gateway. A gateway reference holds the gateway's ID and, for a
gateway of another application, that application's ID. Use `GetGatewayReference` or
`GetEgressGatewayReference` on an imported model to build one. Imported gateways stay outside
the local dependency graph.

The rules on a resource's own properties run when the definition is validated, not when the
resource is built. The project references base Fabric. A platform provider implements the
deployment of these resources. See [DESIGN.md](DESIGN.md).
