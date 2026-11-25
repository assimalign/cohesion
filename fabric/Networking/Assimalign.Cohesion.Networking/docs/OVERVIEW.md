# Assimalign.Cohesion.Networking

The AppHost surface for networking. The [resource model](../../Assimalign.Cohesion.Networking.ResourceModel/docs/OVERVIEW.md)
holds the portable exposure spec, visibility enum, and JSON context.

## AppHost authoring

`NetworkingSection` declares exposures, gateways, egress gateways, and egress rules. Each
`Add` verb accepts a declaration object or its required inputs followed by an optional
synchronous callback. The returned handles are typed. `ExistingNetworkingSection` looks up
gateways and egress gateways in a referenced application. `Permissions.Networking` supplies
the area's permission names.

These types and extensions share `Assimalign.Cohesion.Fabric.Providers` with the builder.
`ExposureVisibility` serves both `ExposureDeclaration` and `ExposureSpec`. The compiler checks
that an exposure targets a program and that gateway and port arguments are typed. The declaration
call checks routes and gateway listeners, and reads the target's available ports from
Programs' `ProgramResource.Ports`.
Concrete declaration types support target-typed initializers. The section uses Authoring's
public, IntelliSense-hidden declaration hooks for provider authors.

References Fabric.Programs and Networking.ResourceModel. See [DESIGN.md](DESIGN.md).
