# Assimalign.Cohesion.Networking

The Networking fabric area: `Cohesion.Networking/exposures`, who may reach a workload's port.
`ExposureSpec` targets a workload through a `$ref` and names a port and an `ExposureVisibility`
(internal or public). `NetworkingJsonContext` is its source-generated JSON contract.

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

References Fabric.Programs. See [DESIGN.md](DESIGN.md).
