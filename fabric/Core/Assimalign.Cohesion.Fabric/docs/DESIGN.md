# Fabric resource model design

## Design intent

The root project is the one vocabulary the application side and the resource manager side share. An AppHost builds a
`ResourceModel` from typed resources; a resource manager receives the same model, validates it, plans it with its
providers and applies it. Neither side needs the other's assembly, so the root references `Assimalign.Cohesion.Core`
and nothing else in `fabric/`.

## Names are paths

**An identifier is a path of names, not a GUID** (decided 2026-12-07). A name is 1 to 63 characters of lowercase ASCII
letters, digits and hyphens, starts with a letter and does not end with a hyphen. The same rule covers tenant,
application and resource names.

| Type | String form |
| --- | --- |
| `TenantId` | `tenants/{tenant}` |
| `ApplicationId` | `tenants/{tenant}/applications/{application}` |
| `ResourceScope` | The path of the owning `TenantId` or `ApplicationId` |
| `ResourceCategory` | `{namespace}/{type}` |
| `ResourceId` | `{namespace}/{type}/{name}` |
| `ResourceAddress` | `{scope}/providers/{namespace}/{type}/resources/{name}` |

A `ResourceId` carries no tenant or application, so a model can move between applications without rewriting its
resources. A `ResourceAddress` pairs it with its owning scope when the full location is needed. The namespace `tenants`
is reserved, so a resource ID can never be read as a tenant or application ID.

**An area adds its category and ID helper as static extension members** (decided 2026-12-08):
`ResourceCategory.WebApp` and `ResourceId.GetWebAppId(name)` live in the Web package, not here. The root lists no
category, so adding an area changes no root file.

## Resource, properties, definition

**A resource is its desired state.** `Resource<TProperties>` holds a name, a category and a settable properties
object. The rejected alternative was an immutable record per resource: a declaration callback reads other resources
and sets properties step by step, and a builder type per resource would have doubled every area's surface.

The builder wraps each resource in a `ResourceDefinition` with its category. The resource holds its local
prerequisites in `DependsOn` and implements `ValidateAsync`. Validation reports a diagnostic code and property path
for each broken rule. Resource Manager can run the same checks after reading a manifest or applying a patch.

Call `Resource.Copy()` or use `Detach()` within a resource to prepare a copy for a desired-state transformation. The typed
resource copies the properties object so the transformation can replace a property on the copy. Bindings
and the values of properties the transformation leaves alone are shared.

**Metadata belongs to the resource.** `Resource.Metadata` starts as an empty, ordinal dictionary on `Resource`.
An AppHost fills it during declaration for people and tools that read resources. Each detached resource gets its
own dictionary.

## Building a model

The diagram shows the passes of `ResourceModelBuilder.Build()`.

```mermaid
flowchart TD
    Steps["Run each deferred step in order"] --> Remote["Resolve every remote model"]
    Remote --> Local["Run each local declaration in order"]
    Local --> Bindings["Expand bindings resource by resource"]
    Bindings --> Definitions["Create one definition per resource"]
```

1. Each deferred step (`Configure`) runs, and its registrations take the step's place in the order.
2. Every remote model resolves. A resolver sees no local resource yet.
3. Every local declaration runs. `ResourceModelContext.Require(id)` returns a resource declared earlier and records
   it as a prerequisite of the one being declared. It throws `KeyNotFoundException` when the resource has not been
   configured.
4. Bindings expand. The builder snapshots a resource's bindings when it reaches that resource, runs each binding's
   `Configure`, and registers the bound resource, which is expanded in turn. A resource that gains or loses a binding
   during this pass fails the build.
5. The builder resolves binding targets by ID, records the final prerequisites, and wraps each resource with its category.

A second `Build()` runs every callback again, so a declaration creates its resource inside the callback.

The builder binds the complete model to one scope. A declaration can inspect `context.Scope` or call
`context.Require<TResource>(scope, id)` to select a resource declared locally or in an imported model.
Only a local lookup adds a prerequisite to the declaration.

**A binding orders two resources.** `ResourceBindingOrder.ReferenceFirst`, the default, makes the owner depend on the
bound resource. `OwnerFirst` makes the bound resource depend on the owner. Identity is built on this: an identity
bound to a Web resource is applied before it.

**A reference stands for a resource declared in another statement.** `ResourceReference<TResource>` carries only the
ID. A later declaration resolves it with `context.Require(reference)` and gets the configured resource of that build.

**A value is a literal or another resource's output.** `ResourceValue<T>` is `Literal(value)` or
`Output(ResourceOutputReference)`. An output reference pairs a `ResourceAddress` with an output name. The address can
belong to either scope (decided 2026-12-16). A resource manager resolves the named output at deployment.

## The document

The default serializer writes the owner's canonical path in `scope` and an ordered array of definitions. A tenant
foundation can use `"scope": "tenants/contoso"`. An application in that tenant uses its full application path.
Each definition pairs its
category with a resource. The JSON converter for that category reads and writes the resource's desired properties.

```json
{
  "scope": "tenants/contoso/applications/storefront",
  "definitions": [
    {
      "category": "cohesion.web/app",
      "resource": {
        "id": "cohesion.web/app/api",
        "name": "api",
        "properties": { "program": { "projectPath": "src/Api.csproj" } }
      }
    }
  ]
}
```

The reader accepts the legacy `application` field as an application scope. If a document contains both
`application` and `scope`, their paths must match. In code, `model.Scope.IsTenant(out var tenant)` and
`model.Scope.IsApplication(out var application)` expose the typed owner.

A resource carries its own `bindings`, `dependsOn` and string-valued `metadata` when populated. A binding carries
the target resource ID and writes `"order": "ownerFirst"` for reverse deployment order. The reader accepts
definition-level `dependsOn` from the Storefront example and requires agreement when both locations are present.

After reading all definitions, the model reader reconnects each binding to the typed resource instance with that ID.
It restores prerequisites implied by bindings and refreshes derived properties using the resource's scoped address. A standalone
resource document carries the target IDs. Resolving those targets requires the containing model.

The JSON reader rejects malformed envelopes, duplicate IDs, unrecognized categories and missing local references.
Provider converters validate their own properties. The built-in converters also reject unknown property names.
An output value carries `$ref` with the full resource address and `output` with the nonblank output name. Both `tenants/{tenant}/providers/…` and
`tenants/{tenant}/applications/{application}/providers/…` are valid address paths.

## Error model

| Failure | Exception |
| --- | --- |
| A malformed name or ID | `FormatException`; `ArgumentException` for a value that is empty |
| A resource required before it is configured | `KeyNotFoundException` |
| A build that breaks a rule of the builder (bindings changed during expansion) | `InvalidOperationException` |
| A JSON manifest that cannot be read | `JsonException` |
| A broken rule on a resource's properties | No exception: a `ResourceDiagnostic` |

Messages come from `src/Properties/ErrorMessages.resx`.

## AOT posture

The Fabric package ships a source generator. It discovers concrete, accessible
`ResourceJsonConverter<TResource>` implementations with a parameterless constructor and emits category registration
at compile time. Registration works on the first manifest read, before the application constructs any provider types.
Provider converters use source-generated JSON metadata or read and write tokens directly.

## Extending

Define a resource and its desired properties in the provider package. Implement validation on the resource and add
an internal JSON converter for its category. A consuming application can then use `ResourceModelSerializer.Default`
for both reading and writing. Another format can implement the four stream methods on `ResourceModelSerializer`.

## Non-goals

- No resource type and no category. Those belong to the areas.
- No deployment. The model says what should exist; `Assimalign.Cohesion.Fabric.ResourceManager` says how it is applied.
- No second document format. `ResourceModelSerializer` is abstract so that one could be added, and only JSON exists.
