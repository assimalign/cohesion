# Assimalign.Cohesion.Fabric.Networking

Use `IResourceModelBuilder.Networking` to declare gateways, exposures, egress gateways, and
egress rules. Exposures name the target's ports and declare either direct visibility or a
route through a gateway. Egress rules name the outbound gateway, destination host, and port.

An exposure records its target and any local gateway as prerequisites. An egress rule
records its source and any local egress gateway. Use `GetGatewayReference` or
`GetEgressGatewayReference` on an imported model to preserve the gateway's owning tenant
and application. These imported resources stay outside the local dependency graph.

The project references base Fabric. A platform provider implements the deployment of these
resources. See [DESIGN.md](DESIGN.md).
