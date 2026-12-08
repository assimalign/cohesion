# Assimalign.Cohesion.Fabric.Networking Design

## Design intent

Fabric.Networking defines desired state for exposing a resource and routing inbound and
outbound traffic. Each platform can realize that intent with its own networking primitives.

## Family map

Fabric.Networking depends on base Fabric for resources, model building, the resource model
document, and typed output references. An exposure can target a resource from any area by its
ID. A routed exposure and an egress rule name their gateway through
`NetworkingGatewayReference<TGateway>`.

## Resources

Each resource derives from `Resource<TProperties>`, the same shape as the web resource, and reads
and writes itself through `ResourceModelReader` and `ResourceModelWriter`.

| Resource | Category | Properties | Definition |
| --- | --- | --- | --- |
| `GatewayResource` | `cohesion.networking/gateway` | `Listeners`, keyed by name, ordinal | `GatewayResourceDefinition` |
| `EgressGatewayResource` | `cohesion.networking/egressGateway` | none | the plain definition |
| `ExposureResource` | `cohesion.networking/exposure` | `Target`, `Ports`, `Visibility`, `Gateway`, `Host`, `Path`, `StripPrefix` | `ExposureResourceDefinition` |
| `EgressRuleResource` | `cohesion.networking/egressRule` | `From`, `Through`, `Host`, `Port` | `EgressRuleResourceDefinition` |

A null `Visibility` on an exposure without a gateway means `Internal`. A gateway reference holds
IDs only: the gateway's `Id` and an optional `Application`, null for the local application. Its
`Tenant` comes from the application. A gateway converts to a local reference implicitly.

## Decisions

- **Rules on a resource's own properties run at admission, not at construction** (decided
  2026-12-08). Each definition's `ValidateAsync` reports a broken rule as an error diagnostic with
  a code and the path of the property. `GatewayListener` is the exception: its `init` accessors
  check the port and the host and throw, so an invalid listener cannot be created, and the reader
  turns their failure into an `InvalidDataException` naming the listener.
- **Checks that need the model stay in `NetworkingSection`.** It requires the target, the source
  and a local gateway to be declared, checks that a local gateway has the expected type, checks
  that a remote gateway is declared by an imported model of that application, and refuses a
  second route on one gateway with the same host and path. A reference whose `Application` is the
  application being built is local: it resolves through the local model, and the route check treats
  it as the same gateway as a reference with no application.
- Hosts can be literals or references to resource outputs. Only a literal host is checked. A
  deployment adapter resolves output values.
- No property is writable through a change; the definitions list nothing in `Writable`.

| Code | Path | Rule |
| --- | --- | --- |
| `NetworkingGatewayListenerRequired` | `listeners` | A gateway declares at least one listener |
| `NetworkingGatewayListenerNameInvalid` | `listeners` | A listener name is not blank |
| `NetworkingGatewayListenerMissing` | `listeners.NAME` | A listener has a value |
| `NetworkingGatewayListenerDuplicate` | `listeners.NAME` | No two listeners share a port and host |
| `NetworkingExposureTargetRequired` | `target` | An exposure names its target |
| `NetworkingExposurePortRequired` | `ports` | An exposure names at least one port |
| `NetworkingExposurePortBlank` | `ports[i]` | A port name is not blank |
| `NetworkingExposurePortDuplicate` | `ports[i]` | A port is named once |
| `NetworkingExposureRouteRequiresGateway` | `gateway` | A host, a path or stripping needs a gateway |
| `NetworkingExposureVisibilityWithGateway` | `visibility` | A routed exposure takes no visibility |
| `NetworkingExposureVisibilityInvalid` | `visibility` | The visibility is a declared value |
| `NetworkingExposurePathInvalid` | `path` | A path starts with `/` |
| `NetworkingExposurePrefixRequiresPath` | `stripPrefix` | Stripping needs a path below `/` |
| `NetworkingExposureHostInvalid` | `host` | A literal host is a valid host name |
| `NetworkingEgressRuleFromRequired` | `from` | A rule names its source |
| `NetworkingEgressRuleThroughRequired` | `through` | A rule names its egress gateway |
| `NetworkingEgressRuleHostRequired` | `host` | A rule names its destination host |
| `NetworkingEgressRuleHostInvalid` | `host` | A literal host is a valid host name |
| `NetworkingEgressRulePortInvalid` | `port` | The port is from 1 to 65535 |

## The document

```json
{ "listeners": { "https": { "port": 443, "host": "*.example.com" }, "http": { "port": 80 } } }
{ "target": "test/services/api", "ports": ["http"], "gateway": { "resource": "cohesion.networking/gateway/shared", "application": "tenants/tenant/applications/edge" }, "host": "shop.example.com", "path": "/shop", "stripPrefix": true }
{ "from": "test/services/api", "through": { "resource": "cohesion.networking/egressGateway/internet" }, "host": "api.example.com", "port": 443 }
```

An egress gateway writes an empty object. Enumerations travel by name. A host is a plain string
when it is a literal and a reference object when it is an output. `target` and `from` are
required on read, and a listener requires its `port`. An unknown property, a missing required
property or a malformed value makes the serializer refuse the document with an
`InvalidDataException` that names the field. Rules the definition checks, such as an empty port
list, are read as written and reported at admission.
