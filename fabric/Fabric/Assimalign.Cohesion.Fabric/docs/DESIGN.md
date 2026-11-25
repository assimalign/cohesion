# Assimalign.Cohesion.Fabric Design

## Design intent

An application is a resource. A stateful ResourceManager stores resources, reconciles them
level-triggered through providers, and drives exactly one platform per environment. This
assembly defines their shared vocabulary. It references nothing
outside the BCL, so the AppHost, the ResourceManager, the fabric areas, and
`cohesion-platforms` can all take it.

## Where it sits

The diagram shows which packages depend on the root. The fabric areas and provider packages
reach it through Authoring, and the ResourceManager reaches providers and platforms through its contracts.
The in-process and out-of-process platforms build on the area contracts.

```mermaid
flowchart LR
    Root["Assimalign.Cohesion.Fabric"]
    Areas["Workloads, Networking"] --> Programs["Fabric.Programs"]
    Storage["Storage"] --> Authoring["Fabric.Authoring"]
    Programs --> Authoring
    Hosting["Fabric.Hosting"] --> Authoring
    Authoring --> Root
    InProcess["Fabric.InProcess"] --> Areas
    InProcess --> Storage
    Provider["Area.ResourceProvider, future"] --> Root
    RM["ResourceManager.Hosting, future"] --> Root
    Platforms["cohesion-platforms Fabric.Platform packages"] --> Areas
```

## Decisions

- **`id` is the address, `uid` is the identity.** `ResourceId` can change when a resource moves
  between applications; `ResourceUid` is a version 7 UUID assigned at create and never reused.
  Every edge (owner, `$ref`, operation, platform label) is stored by uid. Retrofitting this later
  would touch every stored edge, so it is fixed now.
- **Identifiers are value objects.** Each has one grammar, checked once in `IsValid`
  (`general-rules.md`). The grammars are allocation-free span checks in `Internal/FabricGrammar`,
  not regular expressions. A child name is `{owner}.{suffix}`; user names cannot contain a dot, so
  the two never collide.
- **The spec is JSON in the envelope.** `ResourceEnvelope.Spec` is a `JsonElement`, so the store
  and the API stay type-agnostic and a provider owns its spec type and versions.
- **References are structural.** `{ "$ref": "{Namespace}/{type}/{name}", "path": "..." }`, read by
  `FabricRef.TryRead`, with unknown members refused. A closed `FabricStringValueJsonConverter` keeps
  `FabricValue<string>` AOT-safe; a generic converter factory would need reflection.
- **Faults are data.** `FabricFault` carries a closed `FaultCode`, a `FaultDisposition`, a Cohesion
  sentence, and the platform's own `PlatformDetail`, verbatim. Platforms add reasons through their
  `IFabricFaultClassifier`, never codes. A reconcile returns every cause, not the first.
- **Unknown fields are fatal.** `FabricJsonContext` uses `UnmappedMemberHandling.Disallow`.
- **Interface first, with guided bases.** `IFabricPlatform` and `IFabricExtension` are the
  contracts; `FabricPlatform` and `FabricExtension<THub>` are the bases platforms derive from.
- **One registration per platform.** `FabricPlatformRegistration.Create` runs a platform's
  `Configure`, refuses duplicate resource types, duplicate extension host types, another
  platform's extension, and registration after configuration ends.

## Area driver registration

Each area driver contract implements `IFabricDriver` and identifies the portable resource
type it serves. A platform uses `AddDriver<TDriver>` in `Configure`, with the area contract
as `TDriver`. Registration refuses a second driver for either the contract or the resource type.
Consumers find the instance by resource type through `TryGetDriver`.

The caller can pass the portable resource types it needs to `FabricPlatformRegistration.Create`.
After `Configure` returns, creation checks that each requested type has a driver. The overload
without a list is available to callers that only need the platform's contributions, such as its
extensions. An extension registers the settings schema. A platform-native provider owns its
own resource types. Driver coverage comes from `AddDriver<TDriver>`.

## Deliberately absent

| Piece | Waits on |
| --- | --- |
| In-process workload driver and generated program bridge | Stage 2B |
| ResourceManager store, API, and reconciliation | Stage 3 |
| System driver and its registration contract | Platform drivers, phase 5 of the v2 design |

## AOT posture

No reflection. Every JSON contract is source-generated; value objects carry generated converters.

## Non-goals

- No store, reconciler, admission, or API surface: those belong to `ResourceManager.Hosting`.
- No platform code.
