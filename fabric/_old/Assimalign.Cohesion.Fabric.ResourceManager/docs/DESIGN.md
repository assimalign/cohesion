# Fabric resource manager contracts design

## Design intent

A resource manager turns a model into things that exist on a platform. This project fixes what each party to that
work must supply and keeps every party out of the others' assemblies: a provider knows one category, a platform
brings providers, the host composes them, and a caller sees only the client. The design was signed off on
2026-12-07.

The diagram shows who references the contracts.

```mermaid
flowchart LR
    Hosting["Fabric.ResourceManager.Hosting"] --> Contracts["Fabric.ResourceManager"]
    Client["Fabric.ResourceManager.Client"] --> Contracts
    AreaProviders["Fabric.ResourceManager.Area projects"] --> Contracts
    Platforms["Platform packages in cohesion-platforms"] --> Contracts
    Contracts --> PlatformModel["Fabric.Platforms"]
    Contracts --> Fabric["Fabric"]
```

The host, each area's resource manager project and each platform package reference this project. It references the
root model and the platform contracts. Nothing here references a host or an area.

## Decisions

**One resource manager serves one tenant and one platform.** The builder takes a tenant name through `UseTenant`
and a platform through `AddPlatform`. The context exposes them as `TenantId Tenant` and `IResourceManagerPlatform Platform`.
The host requires exactly one of each.

**A provider owns one category.** `IResourceManagerProvider.Category` names it, and the host keeps one provider per
category. The rejected alternative was a provider that claims resources by inspecting them: two providers could then
claim the same resource, and nothing would say which one a new category belongs to.

**Plan, reconcile, release.** A provider has three operations and no create, update or delete:

- `PlanAsync(resource)` returns a `ResourcePlan`. Its `Children` are resources the planned resource owns. Each child
  is handled by the provider of its own category: planned and reconciled before its owner, released after it. This
  is how a Web resource becomes a workload without the Web provider knowing a platform. A child cannot have
  children of its own.
- `ReconcileAsync(context)` converges the platform toward the desired state and reports what it observed:
  `Ready`, `Pending` or `Failed`, the outputs the resource publishes, and diagnostics. It is called for a first apply
  and for every later one, so it must be safe to repeat.
- `ReleaseAsync(context)` removes what the resource owns before it leaves the model. It returns `false` when it could
  not finish.

**The operation context carries everything a provider may read.** `ResourceOperationContext` holds the resource's
address, its desired state, its plan and the outputs recorded so far in its application. A provider resolves a
`ResourceValue<T>.Output` from those outputs and receives no service locator.

**Errors are data.** A provider reports a failed reconcile as a result with diagnostics; it does not throw for a
resource that cannot converge. `ResourceDeployResult` returns the revision and every diagnostic of the deploy.
Exceptions are for a caller's mistake, such as a request against a revision that is no longer current.

**Actions are separate from desired state** (decided 2026-12-07). Use `IResourceManagerBuilder.UseActions`
to register named actions by category with `IResourceManagerPipeline.AddAction<TInput, TOutput>`. The handler
receives the effective resource and the typed input. It returns a `ResourceManagerResult<TOutput>`,
a C# union of the typed output and `ResourceManagerError`. An action can supply a `ResourceModelWriter`
callback for structured output sent over the wire. The same dispatch accepts declarations from
`IResourceActionProvider`. To replace desired properties with public getters and setters, call
`IResourceManagerClient.ChangeAsync` with a `ResourceChangeRequest` that carries a `ResourcePatchDocument`.
`ResourcePatchDocument<TProperties>` selects those properties from the declared properties type.
Resource Manager applies the replacements to a detached copy using the patch contract registered for that category.

**A change and an action name the revision they were made against.** Both requests carry `Revision`, and the host
requires the current revision. A successful change advances that revision by one. `ChangeAsync` returns the
revision after the change and its diagnostics. A refusal leaves the revision unchanged.

**Reads report the current revision.** `GetResourceAsync` returns the resource and application revision.
`GetApplicationsAsync` lists successful deployments in the order they were first stored.
`GetApplicationAsync` returns the application's resource IDs and deploy-time metadata in apply order.
The caller-checked client uses `cohesion.fabric/application/read` for both application reads.

**Metadata is for people and tools that read resources** (decided 2026-12-08). Providers and platforms must not
read metadata or let it affect plans, revisions, hashes, or what they deploy.

**Access is one question.** `IResourceAccessProvider.CheckAccessAsync(credential, permission, scope)` answers whether
the holder of a credential has a permission on an application or on a resource. A permission is a string of the form
`{namespace}/{type}/{operation}`. How identities, role definitions and role assignments produce the answer is the
access provider's business; `Assimalign.Cohesion.Fabric.ResourceManager.Identity` ships one.

## Apply order

`ResourceManagerManifest.Create(model)` returns the model's definitions with every prerequisite before the resource
that needs it. Among resources with no order between them, declaration order is kept. It throws `ArgumentException`
when a definition has no resource, when two definitions carry the same ID, when a prerequisite is not in the model,
and when the prerequisites form a cycle. The message names the resource.

## Error model

| Party | Reports a failure as |
| --- | --- |
| A resource's definition | A `ResourceDiagnostic` from `ValidateAsync` |
| A provider that cannot converge a resource | `ResourceReconcileState.Failed` with diagnostics |
| A provider that cannot release a resource | `false` from `ReleaseAsync` |
| A model that cannot be ordered | `ArgumentException` from `ResourceManagerManifest.Create` |
| A caller's request the host refuses | An exception from the client; the host's design lists them |

Messages come from `src/Properties/ErrorMessages.resx`.

## AOT posture

The host checks an action request's input against `ResourceActionDefinition.InputType` with
`Type.IsInstanceOfType`, which needs no metadata beyond the type itself. The registered handler receives
the checked value as `TInput`.

## Extending

- **A new category:** implement `IResourceManagerProvider` in the area's `Fabric.ResourceManager.<Area>` project, or
  in a platform package when the category needs the platform's client. Register its converter with
  `AddResourceConverters` when the resource is serialized. Register its declared properties with
  `AddPatchContract` when the resource is patchable.
- **A new platform:** implement `IResourceManagerPlatform` in `cohesion-platforms`, return the providers the platform
  brings, and give the platform a `PlatformName`.

## Non-goals

- No host and no store. `Assimalign.Cohesion.Fabric.ResourceManager.Hosting` has both.
- Transport lives in the hosting and client projects. Shared source holds the HTTP envelopes and deployment
  reporter. Structured action input readers use the resource model reader.
- No platform client. A provider that talks to a platform lives in `cohesion-platforms`.
