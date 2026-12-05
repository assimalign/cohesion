# Assimalign.Cohesion.Fabric.Networking Design

## Design intent

Fabric.Networking defines desired state for exposing a resource and routing inbound and
outbound traffic. Each platform can realize that intent with its own networking primitives.

## Family map

Fabric.Networking depends on base Fabric for resources, model building, and typed output
references. An exposure can target a resource from any area through `IResource`. A routed
exposure and an egress rule use typed gateway references.

## Decisions

- `NetworkingSection` configures the model in declaration order and records local prerequisites.
- Gateway listeners, exposure routes, and egress destinations validate their desired settings.
- Imported gateways carry tenant and application IDs alongside the typed resource.
- Hosts can be literals or references to resource outputs. A deployment adapter resolves output
  values and serializes the desired state as required by its platform.
