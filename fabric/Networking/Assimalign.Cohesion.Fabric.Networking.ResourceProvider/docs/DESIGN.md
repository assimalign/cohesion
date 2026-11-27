# Assimalign.Cohesion.Fabric.Networking.ResourceProvider Design

## Design intent

Exposure intent is part of the portable core: "this port is public" is said once and each
platform implements it (a Service and an Ingress on Kubernetes) or emulates it (a loopback port
in process). This project owns the AppHost vocabulary for exposure, gateways, and egress.
[Fabric.Networking.ResourceModel](../../Assimalign.Cohesion.Fabric.Networking.ResourceModel/docs/DESIGN.md)
holds the portable exposure spec.

## Family map

The diagram shows the area references. Fabric.Networking.ResourceProvider references Fabric.Programs
and Fabric.Networking.ResourceModel, which references Fabric.ResourceModel. Fabric.Workloads.ResourceModel
also references Fabric.ResourceModel.
Networking reads effective ports through `ProgramResource.Ports` and checks their ownership with
`PortName`. Both types come from Programs.
Its spec reaches the target through a `$ref`.

```mermaid
flowchart LR
    Networking["Assimalign.Cohesion.Fabric.Networking.ResourceProvider"] --> Programs["Fabric.Programs"]
    Networking --> Model["Fabric.Networking.ResourceModel"] --> Root["Fabric.ResourceModel"]
    Workloads["Fabric.Workloads.ResourceModel"] --> Root
    Networking -.->|"COHFAB001 ✗"| Workloads
```

COHFAB001 rejects the dotted reference from the Networking provider to the Workloads model.

| Assembly | Role |
| --- | --- |
| Assimalign.Cohesion.Fabric.Networking.ResourceProvider | AppHost declarations, handles, and permissions |
| Assimalign.Cohesion.Fabric.Networking.ResourceModel | Portable exposure spec and JSON contract |
| Assimalign.Cohesion.Fabric.Programs | Shared program and port declarations |
| Assimalign.Cohesion.Fabric.ResourceModel | Shared wire and runtime contracts |

## Decisions

- **Portable wire contract and typed declarations.** `ExposureSpec` carries the target, port,
  and visibility. Its init properties leave room for wire additions. Gateway listener names
  and outbound route intent are modeled by the AppHost declarations in stage 2A.
  The provider owns the AppHost `ExposureVisibility` and Fabric.Networking.ResourceModel owns the
  stored `ExposureVisibility`. The emit stage will call
  `NetworkingExposureVisibilityMapping.ToStored` when it produces `ExposureSpec`.
  The stored visibility strings are `internal` and `public`.
- **One import for the typed section.** `NetworkingSection`, `ExternalNetworkingSection`, the
  four handles and declaration types, `GatewayListener`, and `NetworkingAuthorizationExtensions` use
  `Assimalign.Cohesion.Fabric.Providers` so AppHosts discover the area extensions through that import.
  The exposure wire contract keeps its assembly namespace under the
  [namespace rule](../../../../.claude/rules/general-rules.md#every-project-pins-its-rootnamespace-and-code-declares-it).
  Concrete sections expose area verbs, concrete handles expose outputs, and concrete
  declarations support target-typed initializers. These are the declaration exceptions to
  interface-first. Providers use `IFabricApplicationResourceCollection.Declare`,
  `DeclarationCallback`, and `IResourceDeclarationContext` to compose a declaration. External
  lookups use `IExternalApplicationResourceCollection.Reference`. Gateway listeners are sealed
  and read through `IDeclarationMap<GatewayListener>`, and `IDeclaredValue<string>` formats the host.
- **Two overloads per verb.** Each verb takes the resource name and either its declaration object
  or the callback inputs below, followed by an optional synchronous callback.

| Verb | Declaration object | Arguments before the callback |
| --- | --- | --- |
| `AddExposure` | `ExposureDeclaration` | `ProgramResource target` |
| `AddGateway` | `GatewayDeclaration` | `DeclarationMap<GatewayListener> listeners` |
| `AddEgressGateway` | `EgressGatewayDeclaration` | None |
| `AddEgressRule` | `EgressRuleDeclaration` | `PhysicalResource from`, `EgressGateway through`, `PortableValue<string> host`, `int port` |

The compiler refuses wrong handle types, missing required members, untyped port names, and
declaration verbs on external applications. The declaration line checks port ownership,
availability and duplicates, listener names, duplicate host and port combinations, egress port
ranges, and route combinations such as a path without a gateway or explicit visibility with
a gateway.

`NetworkingAuthorizationExtensions` adds static members such as `Permission.NetworkingGatewayRead`.
Each uses `Permission.Create` with its resource type and catalog path. Pause and resume permissions
pass `isSensitive: true`.

## Non-goals

No platform code, no network policy (a platform-native tier T2 type), no DNS.
