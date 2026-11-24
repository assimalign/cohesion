# Assimalign.Cohesion.Fabric Design

## Design intent

An application is a resource. A stateful ResourceManager stores resources, reconciles them
level-triggered through providers, and drives exactly one platform per environment. This
assembly defines their shared vocabulary and hosts the AppHost builder. It references nothing
outside the BCL, so the AppHost, the ResourceManager, the fabric areas, and
`cohesion-platforms` can all take it.

## Where it sits

The diagram shows which packages depend on the root. The fabric areas and provider packages
reference it, and the ResourceManager reaches providers and platforms through its contracts.
The in-process and out-of-process platforms build on the area contracts.

```mermaid
flowchart LR
    Root["Assimalign.Cohesion.Fabric"]
    Areas["Workloads, Networking, Storage"] --> Root
    InProcess["Fabric.InProcess"] --> Areas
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

## AppHost declaration boundaries

- **One import for authoring.** `CohesionApplication`, sections, declaration infrastructure,
  resource handles, typed references, and authorization types declare
  `Assimalign.Cohesion.Fabric.Providers`. This file-level exception to each assembly's namespace
  pin lets AppHosts pick up typed area and platform extensions with the same import as the
  root builder. Assembly dependency rules still apply.
  See the [namespace rule](../../../../.claude/rules/general-rules.md#every-project-pins-its-rootnamespace-and-code-declares-it).
- **Concrete types for the authoring syntax.** Sections expose typed verbs, declaration objects
  support target-typed `new() { ... }`, and concrete handles carry resource-specific members.
  These types are the marked exception to interface-first. Interfaces such as `IResourceScope`,
  `IProject<TResource>`, and `IPlatformBlock` give extensions a common contract across assemblies.
- **Public seams for extension authors.** Members marked `EditorBrowsable(Never)` let shipped
  and external providers create and validate declarations without access to root internals.
  `ResourceSection` and `ProgramSection` constructors wire typed handles to the scope.
  `Callback`, `Declared`, `DeclarationContext`, and the block helpers share checks and collect
  declaration facts. Generated project markers use `AppHostProject.Generated` or
  `ProgramProject.Of`. The builder's `Count` and `Describe` support verification. The shared
  `Add(string, object)` exists to report a compile-time error and directs callers to typed verbs.
- **Two ways to supply declaration data.** The generic resource and program section templates
  each offer `Add` with a declaration object or with an optional synchronous
  `Action<TDeclaration>`. The program form requires the project type in both overloads.
  `Authorization.AddRoleDefinition` accepts a `RoleDefinitionDeclaration` or a description followed
  by an optional callback. Assigning an existing role uses `AddRoleAssignment(Role, Principal)`.
- **Checks run where the required information exists.** The compiler rejects missing
  `required` members, wrong project kinds, assigning a secret handle to a portable property,
  and reading write-only declarations. The declaration line checks values and graph rules such
  as duplicate names, incompatible platform scopes, repeated callback writes, reused declarations,
  reserved role names, and roles from a different builder. An `async void` callback can compile,
  so the callback guard refuses it when invoked.

## Runner seam

`RunAsync` validates the command and option, checks unused declarations and application role
scope, and hands a `FabricApplicationDefinition` to `IFabricApplicationRunner`. Invalid CLI
arguments return exit code 2 before the runner is invoked. `FabricApplicationRunner.Register`
is the SDK-facing registration point, hidden from IntelliSense and limited to one registration
per process. The default runner prints a declaration summary and returns 0. The root owns this
handoff so the area packages can describe resources without depending on runtime services.

The diagram shows the handoff from the builder through the root contracts to the runner.

```mermaid
flowchart TD
    Builder["CohesionApplicationBuilder.RunAsync"] --> Check["Check arguments and application declarations"]
    Check --> Definition["FabricApplicationDefinition"]
    Definition --> Runner["IFabricApplicationRunner"]
```

## Deliberately absent

The v2 design is approved. Decisions 2, 4, and 9 in §15 are settled. Roles, permissions, and
principals already have their AppHost types in the root.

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
