# Assimalign.Cohesion.Fabric.Networking.ResourceManager

> **Status, 2026-12-07.** This project is parked and is not built. This document describes the removed AppHost surface.

The AppHost surface for networking. The [resource model](../../Assimalign.Cohesion.Fabric.Networking/docs/OVERVIEW.md)
holds the portable exposure spec, visibility enum, and JSON context.

## AppHost declarations

`NetworkingSection` declares exposures, gateways, egress gateways, and egress rules. Each
`Add` verb accepts a declaration object or its required inputs followed by an optional
synchronous callback. The returned handles are typed. `ExternalNetworkingSection` looks up
gateways and egress gateways in a referenced application. Static members such as
`Permission.NetworkingGatewayRead` supply the area's permission names.

Networking's AppHost types and extensions use `Assimalign.Cohesion.Fabric.Providers`.
The provider's `ExposureVisibility` is the AppHost vocabulary for `ExposureDeclaration`.
Fabric.Networking.ResourceModel owns the stored visibility in `ExposureSpec`. The compiler checks
that an exposure targets a program and that gateway and port arguments are typed. The declaration
call checks routes and gateway listeners, and reads the target's available ports from
Programs' `ProgramResource.Ports`.
Concrete declaration types support target-typed initializers. The sections use
`IFabricApplicationResourceCollection` to declare resources and
`IExternalApplicationResourceCollection` to look them up in another application.

References Fabric.Programs and Fabric.Networking.ResourceModel. See [DESIGN.md](DESIGN.md).
