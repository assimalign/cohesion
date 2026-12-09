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
| `ResourceCategory` | `{namespace}/{type}` |
| `ResourceId` | `{namespace}/{type}/{name}` |
| `ResourceAddress` | `tenants/{tenant}/applications/{application}/providers/{namespace}/{type}/resources/{name}` |

A `ResourceId` carries no tenant or application, so a model can move between applications without rewriting its
resources. A `ResourceAddress` pairs it with an application when the full location is needed. The namespace `tenants`
is reserved, so a resource ID can never be read as a tenant or application ID.

**An area adds its category and ID helper as static extension members** (decided 2026-12-08):
`ResourceCategory.WebApp` and `ResourceId.GetWebAppId(name)` live in the Web package, not here. The root lists no
category, so adding an area changes no root file.

## Resource, properties, definition

**A resource is its desired state.** `Resource<TProperties>` holds a name, a category and a settable properties
object. The rejected alternative was an immutable record per resource: a declaration callback reads other resources
and sets properties step by step, and a builder type per resource would have doubled every area's surface.

**The build creates the definition** (decided 2026-12-06). After every declaration has run, the model builder calls
`Resource.CreateDefinition(dependsOn)` once per resource. A package overrides it to return its own
`ResourceDefinition<TResource>`, which carries three things the resource does not:

- `DependsOn`, the IDs of the resources in the same model that must be applied first.
- `ValidateAsync`, the rules on the resource's properties. A broken rule is a `ResourceDiagnostic` with a code and the
  path of the property, added to the `ResourceValidationContext`. Construction checks arguments only, so a model with
  several mistakes reports all of them.
- `Writable`, the properties a change through the resource manager's API may replace.

**A change replaces listed properties on a copy** (decided 2026-12-07). `ResourceDefinition.WithChanges(changes)`
copies the resource, sets each named property through its `ResourceWritableProperty`, and returns a definition for
the copy with the same prerequisites. It throws when the resource has `AllowStateChange` set to `false`, when a
property is not listed or is named twice, and when a value is missing or has the wrong type. The original resource is
left as it is, so a change that fails validation costs nothing.

Derived resources can call `Detach()` to prepare a copy for a desired-state transformation. The typed
resource copies the properties object so the transformation can replace a property on the copy. Bindings
and the values of properties the transformation leaves alone are shared.

**Metadata belongs to the resource.** `IResource.Metadata` starts as an empty, ordinal dictionary on `Resource`.
An AppHost fills it during declaration for people and tools that read resources. Each detached resource gets its
own dictionary. A resource change carries the metadata forward while applying only the desired properties named by
the definition.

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
3. Every local declaration runs. `IResourceModelContext.Require(id)` returns a resource declared earlier and records
   it as a prerequisite of the one being declared. It throws `KeyNotFoundException` when the resource has not been
   configured.
4. Bindings expand. The builder snapshots a resource's bindings when it reaches that resource, runs each binding's
   `Configure`, and registers the bound resource, which is expanded in turn. A resource that gains or loses a binding
   during this pass fails the build.
5. Each resource creates its definition from its final prerequisites.

A second `Build()` runs every callback again, so a declaration creates its resource inside the callback.

**A binding orders two resources.** `ResourceBindingOrder.ReferenceFirst`, the default, makes the owner depend on the
bound resource. `OwnerFirst` makes the bound resource depend on the owner. Identity is built on this: an identity
bound to a Web resource is applied before it.

**A reference stands for a resource declared in another statement.** `ResourceReference<TResource>` carries only the
ID. A later declaration resolves it with `context.Require(reference)` and gets the configured resource of that build.

**A value is a literal or another resource's output.** `ResourceValue<T>` is `Literal(value)` or
`Output(ResourceOutputReference)`. An output reference names the tenant, the application, the resource and the output,
so a resource manager resolves it at deployment and no string is interpolated.

## The document

`ResourceModelSerializer.Default` writes a model as JSON and reads it back. The envelope belongs to this project and
each resource writes and reads its own properties:

```json
{
  "application": "tenants/contoso/applications/storefront",
  "resources": [
    {
      "id": "cohesion.web/app/api",
      "dependsOn": ["cohesion.identity/identity/api"],
      "bindings": [{ "resource": "cohesion.identity/identity/api" }],
      "metadata": { "owner": "payments" },
      "properties": { }
    }
  ]
}
```

`dependsOn`, `bindings`, and `metadata` are written only when they have entries. A binding writes `"order": "ownerFirst"`
only for that order. The document writes `allowStateChange` only when it is `false`.
The `metadata` object accepts unique, nonempty, case-sensitive keys and string values. An invalid entry fails with
`InvalidDataException` naming the field.

**A resource writes itself; no JSON type mirrors it** (decided 2026-12-07). `Resource.WriteProperties(writer)` writes property names and
values through `ResourceModelWriter`. A type that is read back implements `IResourceReadable<TSelf>`, whose static
`Read(address, reader)` accepts what `WriteProperties` wrote. The rejected alternative was a source-generated JSON
contract per resource: it needs a second type per resource and a JSON dependency in every area package. With the
reader and the writer, no public signature of an area names a `System.Text.Json` type.

**Unknown fields are fatal.** The reader records each property it hands out. After a resource has read its
properties, and again after the envelope is read, `EnsureAllRead` throws `InvalidDataException` naming the property
that nobody read. The JSON parser refuses a duplicated field.
A category that the `ResourceModelSerializerContext` does not list, a duplicated ID, a prerequisite
or binding that names a missing resource, and a resource whose `Read` throws all refuse the document with
`InvalidDataException`.

**A read model is not built again.** A read resource carries the bindings that were written, so prerequisites and
order survive, and no binding callback runs a second time.

A standalone resource document uses the same entry reader and writer, with binding target IDs
and order. A complete model read also resolves the targets. Structured HTTP change and action
values can implement `IResourceModelWritableValue` and declare a reader using `ResourceModelReader`.

## Error model

| Failure | Exception |
| --- | --- |
| A malformed name or ID | `FormatException`; `ArgumentException` for a value that is empty |
| A resource required before it is configured | `KeyNotFoundException` |
| A build that breaks a rule of the builder (bindings changed during expansion) | `InvalidOperationException` |
| A change that is not allowed | `InvalidOperationException`, or `ArgumentException` for a bad value |
| A document that cannot be read | `InvalidDataException` |
| A broken rule on a resource's properties | No exception: a `ResourceDiagnostic` |

Messages come from `src/Properties/ErrorMessages.resx`.

## AOT posture

The project uses no reflection over resource types. `ResourceModelSerializerContext.Add<TResource>()` captures the
static `Read` of the type argument, `ResourceWritableProperty.Create<TProperties, TValue>` captures a typed setter,
and the JSON reader and writer use `Utf8JsonWriter` and `JsonDocument` directly, with no `JsonSerializer` call.

## Extending

A new resource type lives in an area package and follows the area design rules in
[`.claude/rules/fabric.md`](../../../../.claude/rules/fabric.md): derive from `Resource<TProperties>`, add the
category and the ID helper as static extension members, override `CreateDefinition` when the type has rules or
writable properties, and implement `WriteProperties` and `IResourceReadable<TSelf>` when the type is serialized.

## Non-goals

- No resource type and no category. Those belong to the areas.
- No deployment. The model says what should exist; `Assimalign.Cohesion.Fabric.ResourceManager` says how it is applied.
- No second document format. `ResourceModelSerializer` is abstract so that one could be added, and only JSON exists.
