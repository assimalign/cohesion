# Assimalign.Cohesion.Networking Design

## Design intent

Exposure intent is part of the portable core: "this port is public" is said once and each
platform implements it (a Service and an Ingress on Kubernetes) or emulates it (a loopback port
in process). This project owns the AppHost vocabulary for exposure, gateways, and egress.
[Networking.ResourceModel](../../Assimalign.Cohesion.Networking.ResourceModel/docs/DESIGN.md)
holds the portable exposure spec.

## Dependency direction

The diagram shows the area references. Networking references Fabric.Programs and its resource
model, which references Fabric.ResourceModel. Workloads also references Fabric.Programs.
Networking reads effective ports through `ProgramResource.Ports` and checks their ownership with
`PortName`. Both types come from Programs.
Its spec reaches the target through a `$ref`.

```mermaid
flowchart LR
    Networking["Assimalign.Cohesion.Networking"] --> Programs["Fabric.Programs"]
    Networking --> Model["Networking.ResourceModel"] --> Root["Fabric.ResourceModel"]
    Workloads["Assimalign.Cohesion.Workloads"] --> Programs
    Networking -.->|"COHFAB001 ✗"| Workloads
```

The dotted edge is the reference COHFAB001 rejects (rule F4).

## Decisions

- **Portable wire contract and typed declarations.** `ExposureSpec` carries the target, port,
  and visibility. Its init properties leave room for wire additions. Gateway listener names
  and outbound route intent are modeled by the AppHost declarations in stage 2A.
  `ExposureVisibility` lives in Networking.ResourceModel and uses the Providers namespace for
  AppHost declarations.
- **One import for the typed section.** `NetworkingSection`, `ExistingNetworkingSection`, the
  four handles and declaration types, `GatewayListener`, and `NetworkingPermissions` use
  `Assimalign.Cohesion.Fabric.Providers` so AppHosts discover the extensions with the builder.
  The exposure wire contract keeps its assembly namespace under the
  [namespace rule](../../../../.claude/rules/general-rules.md#every-project-pins-its-rootnamespace-and-code-declares-it).
  Concrete sections expose area verbs, concrete handles expose outputs, and concrete
  declarations support target-typed initializers. These are the authoring exceptions to
  interface-first. The section calls the public, IntelliSense-hidden Authoring helpers
  `IResourceScope`, `Callback`, and `DeclarationContext`. These helpers are for extension authors.
- **Two overloads per verb.** Each verb takes the resource name and either its declaration object
  or the callback inputs below, followed by an optional synchronous callback.

| Verb | Declaration object | Arguments before the callback |
| --- | --- | --- |
| `AddExposure` | `ExposureDeclaration` | `ProgramResource target` |
| `AddGateway` | `GatewayDeclaration` | `DeclarationMap<GatewayListener> listeners` |
| `AddEgressGateway` | `EgressGatewayDeclaration` | None |
| `AddEgressRule` | `EgressRuleDeclaration` | `PhysicalResource from`, `EgressGateway through`, `PortableValue<string> host`, `int port` |

The compiler refuses wrong handle types, missing required members, untyped port names, and
declaration verbs on existing applications. The declaration line checks port ownership,
availability and duplicates, listener names, duplicate host and port combinations, egress port
ranges, and route combinations such as a path without a gateway or explicit visibility with
a gateway.

## Non-goals

No platform code, no network policy (a platform-native tier T2 type), no DNS.
