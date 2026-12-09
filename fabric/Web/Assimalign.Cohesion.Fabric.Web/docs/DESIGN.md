# Assimalign.Cohesion.Fabric.Web design

## Design intent

A Web application is the first program resource of the application model: a resource whose desired state names a
project to run. This project holds only that desired state, its document form and its rules. It knows nothing about
how a Web application runs; `Fabric.ResourceManager.Web` decides that. The same split holds for every area: the
model project is what an application references, and the resource manager project is what a resource manager
references.

## Family map

The diagram shows the references among the projects a Web resource touches. An arrow means "references".

```mermaid
flowchart LR
    Web["Fabric.Web"] --> Programs["Fabric.Programs"]
    Programs --> Fabric["Fabric"]
    RmWeb["Fabric.ResourceManager.Web"] --> Web
    RmWeb --> Rm["Fabric.ResourceManager"]
    RmWeb --> Workloads["Fabric.Workloads"]
    RmWeb --> Identity["Fabric.Identity"]
```

`Fabric.Web` references `Fabric.Programs` only. It references no other area model: an identity is attached to a
Web resource through `WithIdentity`, which `Fabric.Identity` adds to every resource.

## The resource follows the shared shape

`WebResource` has the shape every fabric resource has (decided 2026-12-08): it takes its name in its constructor,
holds a `Properties` object with settable members, writes and reads itself through the resource model document,
and returns its own definition.

| Piece | Type | Holds |
| --- | --- | --- |
| Resource | `WebResource : ProgramResource<WebResourceProperties>` | The name, the category `cohesion.web/app`, the bindings |
| Properties | `WebResourceProperties : ProgramResourceProperties` | `Program`, `Cors`, `UpstreamUrl` |
| Definition | `WebResourceDefinition` | The validation rules and the writable list |

**Why `Program` is on the base properties.** `Fabric.Programs` declares `ProgramInfo` for program project paths,
assembly names and published images. `builder.Web.AddProject<TProject>` sets the project path and assembly name
before the callback runs.

**Why the section is `ProgramResourceBuilder` and not a Web type.** A program area's section is the same for every
program resource: a name, a project, a callback (decided 2026-12-08). Web supplies only the factory that creates
the resource, `(name, _) => new WebResource(name)`.

## The document

A Web resource writes three properties:

```json
{
  "id": "cohesion.web/app/storefront",
  "properties": {
    "program": { "projectPath": "../Storefront/Storefront.csproj", "assemblyName": "Storefront" },
    "cors": { "allowedOrigins": ["https://www.contoso.com"] },
    "upstreamUrl": {
      "$ref": "tenants/contoso/applications/catalog/providers/cohesion.web/app/resources/catalog-api",
      "output": "url"
    }
  }
}
```

`program.image` carries a published image when set. It may appear without `program.projectPath`.
`upstreamUrl` is left out when it is not set, is a string when it is a literal URL, and is the object above when
it refers to an output. `WebResource.ReferenceUrl` creates that reference for the `url` output of a Web
application; the instance overload refers to the resource it is called on, and the static overload to a Web
application by name. An unknown field in `properties` is refused when the document is read, as for every resource.

## Rules are diagnostics

`WebResourceDefinition.ValidateAsync` reports a broken rule as an error diagnostic with a code and a property
path. It does not throw, and the resource's constructor and setters check nothing, so a model with a broken rule
can still be built, read and shown.

| Code | Path | Rule |
| --- | --- | --- |
| `WebProjectPathMissing` | `program.projectPath` | The resource names a project path or an image |
| `WebCorsOriginInvalid` | `cors.allowedOrigins[{index}]` | Each origin is an absolute `http` or `https` origin with a host and an optional port: no path, query, fragment, user information, wildcard, percent-encoding or whitespace |

An application's host and a resource manager's host both run the validation before they act on the model, so
neither rule is checked twice in two forms.

## What a change may replace

The definition's writable list holds one property, `cors`. A change through the resource manager's API may replace
the cross-origin settings of a deployed Web application and nothing else (the writable list was decided
2026-12-07). The program and the upstream URL change only through a deploy. The same CORS value reader
and writer serve the resource document and structured HTTP property changes.

## Error model

| Condition | Result |
| --- | --- |
| A broken rule above | An error diagnostic from `ValidateAsync` |
| An empty name passed to the constructor | `ArgumentException` |
| An empty tenant, application or name passed to `ReferenceUrl` | `ArgumentException` |
| An unknown field, or a value of the wrong kind, in the document | `InvalidDataException` from the root's reader |

## AOT posture

No reflection and no serializer: the resource writes and reads its document through the root's writer and reader.

## Known gaps

- `Cors` and `UpstreamUrl` are declared, validated and stored, and nothing applies them yet: the Web provider
  plans a workload from the program and the identity only.
- Nothing resolves an output reference to a value yet. A provider can read an output recorded in the same
  application from its operation context; an output of another application is not available to it.

## Non-goals

- No listener, route or middleware settings. Those belong to the Web application's own program, composed with
  `resources/Web`.
- No reference to `resources/Web`. The model names a project; it does not load it.
