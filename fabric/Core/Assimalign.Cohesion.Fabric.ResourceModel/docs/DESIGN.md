# Assimalign.Cohesion.Fabric.ResourceModel Design

## Design intent

An application is a resource. A stateful ResourceManager stores resources, reconciles them
level-triggered through providers, and drives exactly one platform per environment. This
assembly defines their shared vocabulary. It references nothing
outside the BCL, so the AppHost, the ResourceManager, the fabric areas, and
`cohesion-platforms` can all take it.

## Where it sits

Each area ResourceModel and the Fabric root reference the shared model directly. The area
ResourceProviders compose their models with Fabric or Fabric.Programs. Fabric.Hosting composes
AppHosts through Fabric. InProcess uses the three area providers and Fabric.Workloads.ResourceModel.
The diagram shows these direct references within fabric.

```mermaid
flowchart LR
    Root["Fabric.ResourceModel"]
    Fabric["Assimalign.Cohesion.Fabric"] --> Root
    Programs["Fabric.Programs"] --> Fabric
    Hosting["Fabric.Hosting"] --> Fabric
    Workloads["Fabric.Workloads.ResourceProvider"] --> Programs
    Workloads --> WorkloadModel["Fabric.Workloads.ResourceModel"] --> Root
    Networking["Fabric.Networking.ResourceProvider"] --> Programs
    Networking --> NetworkModel["Fabric.Networking.ResourceModel"] --> Root
    Storage["Fabric.Storage.ResourceProvider"] --> Fabric
    Storage --> StorageModel["Fabric.Storage.ResourceModel"] --> Root
    InProcess["Fabric.InProcess"] --> Workloads
    InProcess --> Networking
    InProcess --> Storage
    InProcess --> WorkloadModel
```

COHFAB002 enforces the model boundaries. External platform packages consume the area models
for their runtime contracts.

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
- **Interface first, with guided bases.** Platforms can implement `IFabricPlatform` and
  `IFabricPlatformOptionsReader` using `FabricPlatform` and `FabricPlatformOptionsReader<TOptions>`.
  `IFabricResourceProvider` is the provider contract. `FabricResourceProvider` forwards its
  members to protected abstract hooks for the manifest, validation, planning, reconciliation,
  release, and actions. `ResourcePlan` and `ResourceReconcileResult` carry `ResourcePlanChild`
  entries with a `Tier` for each child's place in a composite.
- **One registration per platform.** `FabricPlatformRegistration.Create` runs a platform's
  `Configure`, refuses duplicate resource types, duplicate extension host types, another
  platform's extension, and registration after configuration ends.

Resource references and environment declarations share the environment name grammar through
`ResourceName.TryCreateEnvironmentValue`.

## Area driver registration

Fabric.ResourceModel owns `IFabricDriver`, `IFabricPlatformRegistry`, and `FabricPlatformRegistration`.
Each area driver contract implements `IFabricDriver` and identifies the portable resource type it
serves. A platform calls `IFabricPlatformRegistry.AddDriver<TDriver>` in `Configure`, using the area
contract as `TDriver`. The registry refuses a second driver for either the contract or the resource
type. Consumers find the instance by resource type through `TryGetDriver`.

`FabricPlatformRegistration.Create(platform, requiredResourceTypes)` checks driver coverage after
`Configure` returns. The overload without a required list lets callers inspect registrations such
as options readers, platform-native providers, or fault classifiers.

## Deliberately absent

| Piece | Waits on |
| --- | --- |
| ResourceManager store, API, and reconciliation | Stage 3 |
| System driver and its registration contract | Platform drivers, phase 5 of the v2 design |

## AOT posture

No reflection. Every JSON contract is source-generated; value objects carry generated converters.

## Non-goals

- No store, reconciler, admission, or API surface: those belong to `ResourceManager.Hosting`.
- No platform code.
