# Fabric resource manager host design

## Design intent

The host is the one place where a model meets its providers. It serves one tenant on one platform with a provider per category,
and it owns the order of work: select, order, validate, plan, apply, release, store. A provider never sees another
provider, and a caller never sees a provider at all. The contracts it implements are in
`Assimalign.Cohesion.Fabric.ResourceManager`, whose design was signed off on 2026-12-07.

## Composition

`ResourceManagerBuilder.Build()` creates the context from the name set with `UseTenant` and the platform, collects the platform's providers and then
the ones added with `AddProvider`, and returns a `ResourceManagerHost` (decided 2026-12-07). It throws
`InvalidOperationException` when the tenant is missing, when no platform or more than one was added, when two
providers operate the same category, and when the builder has already built. `UseTenant` and `AddAccessProvider`
each throw on a second call. `ResourceManagerContext.Tenant` holds the configured `TenantId`.

`AddResourceConverters` registers a package's converters for HTTP model deployments and resource reads.
`AddPatchContract` registers the declared properties used to apply local and HTTP patches. Each
category can have one converter and one patch contract.

## A deploy

The host checks the model's tenant before selecting resources or creating application state. A foreign tenant gets one
`TenantMismatch` error that names the model's tenant and a revision of zero. The diagram shows the remaining passes.

```mermaid
flowchart TD
    Select["Select the platform's resources"] --> Order["Put definitions in apply order"]
    Order --> Validate["Validate each definition and require a provider"]
    Validate --> Plan["Plan each resource and its children"]
    Plan --> Apply["Reconcile to readiness in order, children before their owner"]
    Apply --> Release["Release what the model no longer declares"]
    Release --> Store["Store the state and raise the revision"]
```

1. **Select.** `model.SelectPlatform(platformName)` keeps the portable resources and those of this platform.
2. **Order.** `ResourceManagerManifest.Create` puts every prerequisite before the resource that needs it. A model that
   cannot be ordered throws `ArgumentException`; this is the one failure of a deploy that is an exception.
3. **Validate.** Each definition's `ValidateAsync` runs with a fresh context, and each resource needs a provider for
   its category (`ProviderMissing`). Every resource is checked before the deploy stops, so the result lists all the
   errors of the model.
4. **Plan.** Each resource's provider plans it. Each child of the plan is planned by the provider of the child's
   category. A child that plans children of its own is an error (`ChildNested`): one level is supported.
5. **Apply.** Resources are reconciled in apply order, with the children of a resource before their owner. The host
   records outputs from the final `Ready` result for later reconciles. A `Failed` result ends the deploy. The host
   adds `ReconcileFailed` when the provider supplied no error diagnostic.
6. **Release.** What the stored state has and the new model does not is released in reverse apply order, a resource
   before its children. A release that returns `false` adds the warning `ReleaseIncomplete` and keeps the resource's
   outputs.
7. **Store.** The new state replaces the old one and the revision rises by one.

**Nothing is stored until the end.** A deploy that ends in pass 3, 4 or 5 returns its diagnostics with the revision
it started from, and the host still holds the state it had. A deploy that ends in pass 5 may already have applied
earlier resources to the platform; the next deploy reconciles them again, which is why a reconcile must be safe to
repeat.

**The resource manager waits for readiness** (decided 2026-12-09). When a provider returns `Pending`, the host
calls the same provider with the same context. The delay starts at 25 milliseconds and doubles to a maximum of one
second. Each resource and plan child has its own deadline, measured from its first reconcile using `TimeProvider`.
`ResourceManagerBuilder.UseReadinessTimeout` sets the budget, which defaults to two minutes. The wait observes
cancellation. A ready or failed reconcile contributes only its final diagnostics. The host reconciles after each
delay, including the final delay to the deadline. If that reconcile still reports `Pending` at or after the deadline,
the host keeps its diagnostics and adds `ReconcileTimedOut`. This ends the deploy without storing state or
advancing the revision.

**A resource diagnostic names its resource.** The host puts the affected resource's ID on each diagnostic that names
none, and keeps the ID a provider set. `TenantMismatch` applies to the entire application.

**One operation runs at a time per application.** A deploy, a read, a change and the lookup for an action take the
application's gate. Two applications do not wait for each other.

## A change

`ChangeAsync(request)` replaces properties of one deployed resource (decided 2026-12-07):

1. The request's revision must be the current one, or the call throws `InvalidOperationException`.
2. The Resource Manager patch document checks the declared properties contract and builds a changed copy. A read-only
   field, a repeated field, or an invalid value causes the patch to fail.
3. The changed definition is validated. An error returns the diagnostics and the unchanged revision.
4. The changed resource is planned and reconciled, with its children. Each uses the same readiness wait as a deploy.
5. The stored resource is replaced and the application revision rises by one. A second request carrying the previous
   revision is stale.

When the reconcile fails, nothing is stored and a provider may already have applied part of the change to the
platform. Whether the apply step should be all or nothing is open.

A deploy overrides a change: the next deploy stores the model's properties (decided 2026-11-19).
The change request addresses desired properties with public getters and setters. Metadata changes only with a deploy.
The result carries diagnostics and the revision after the operation.

## Application runner

`ResourceManagerHost.AsRunner()` adapts the host to `IApplicationRunner` from the Fabric.Application
contracts (decided 2026-12-09). Submissions share startup on the host. Each submission deploys its model and writes
the revision, followed by diagnostics. Errors go to standard error, and other diagnostics go to standard output.
A submission throws `InvalidOperationException` on an error diagnostic or when the host is stopping, stopped
or disposed. The caller that built the host owns its stop and disposal.

## An action

`InvokeActionAsync(request)` checks the revision, finds the resource, and looks up the action by category and name.
The registry is configured with `UseActions` and includes actions declared by `IResourceActionProvider`.
A duplicate category and name fails at build time. An undeclared action throws `InvalidOperationException`.
An input of the wrong type throws `ArgumentException`. The handler runs outside the application's gate
and returns either the output or a `ResourceManagerError`.

## Access

`ResourceManagerHost` is the in-process surface for the code that composed it. Reads, changes and actions for a
foreign tenant fail with the same exception and message as an application with no deployment. An action's request
tenant must also match the tenant in its application ID.
`AsCaller(credential)` returns a client that asks the access provider before every call and throws
`UnauthorizedAccessException` when the answer is no.

| Call | Permission | Scope |
| --- | --- | --- |
| `DeployAsync` | `cohesion.fabric/application/deploy` | The application |
| `GetApplicationAsync`, `GetApplicationsAsync` | `cohesion.fabric/application/read` | Each application |
| `GetResourceAsync` | `{namespace}/{type}/read` | The resource |
| `ChangeAsync` | `{namespace}/{type}/write` | The resource |
| `InvokeActionAsync` | `{namespace}/{type}/actions/{verb}` | The resource |

`{namespace}/{type}` is the resource's category. `AsCaller` throws `InvalidOperationException` when the resource
manager was built without an access provider. The application list keeps only entries the caller can read.

## HTTP

`ResourceManagerBuilder.UseHttp(IPEndPoint)` adds a private Web application as a hosted service.
It starts and stops with the resource manager. Port zero selects an available port. Read
`ResourceManagerHost.HttpEndpoint` after startup to get the bound address. A non-loopback bind
requires an access provider (decided 2026-12-09).

| Request | Operation |
| --- | --- |
| `PUT /tenants/{tenant}/applications/{application}` | `DeployAsync` |
| `GET /tenants/{tenant}/applications` | `GetApplicationsAsync` |
| `GET /tenants/{tenant}/applications/{application}` | `GetApplicationAsync` |
| `GET /tenants/{tenant}/applications/{application}/providers/{namespace}/{type}/resources/{name}` | `GetResourceAsync` |
| `PATCH /tenants/{tenant}/applications/{application}/providers/{namespace}/{type}/resources/{name}` | `ChangeAsync` |
| `POST /tenants/{tenant}/applications/{application}/providers/{namespace}/{type}/resources/{name}/actions/{verb}` | `InvokeActionAsync` |

The application and resource paths follow `ApplicationId.Value` and `ResourceAddress.Value`.
The client percent-encodes each segment as UTF-8. Web.Hosting decodes the request path before
routing. A request for another tenant receives 404. Give `ResourceManagerClient.Create` the root
HTTP address and tenant separately. The client does not support a path prefix.

An access provider makes `Authorization: Bearer <credential>` mandatory. The listener checks for
the credential before it checks the tenant and passes it to `AsCaller`. Without a provider the
listener accepts loopback requests.

IDs are strings in their value form. Enums are camelCase strings. The PUT body is a model document. The resource read
wraps a resource document with its revision. The public serializer writes and reads both documents
and structured values. A standalone resource carries binding target IDs and order without
embedding target properties. The host resolves the declared change or action and materializes
unread values after access and revision checks. JSON envelope fields are strict.

### Wire examples

**PUT application**

Request

```json
{"application":"tenants/demo/applications/storefront","resources":[{"id":"cohesion.web/app/api","metadata":{"owner":"store"},"properties":{"program":{"projectPath":"web/app.csproj"}}}]}
```

Response

```json
{"revision":1,"diagnostics":[{"severity":"warning","code":"TestWarning","message":"Applied with a warning.","path":null,"resource":"cohesion.web/app/api"}]}
```

**GET applications**

Empty request body. Response

```json
[{"application":"tenants/demo/applications/storefront","revision":1}]
```

**GET application**

Empty request body. Response

```json
{"application":"tenants/demo/applications/storefront","revision":1,"resources":[{"id":"cohesion.web/app/api","metadata":{"owner":"store"}}]}
```

**GET resource**

Empty request body. Response

```json
{"revision":1,"resource":{"id":"cohesion.web/app/api","metadata":{"owner":"store"},"properties":{"program":{"projectPath":"web/app.csproj"},"cors":{"allowedOrigins":[]}}}}
```

**PATCH resource**

Request

```json
{"revision":1,"changes":[{"property":"cors","value":{"allowedOrigins":["https://example.test"]}}]}
```

Each entry requires `value`. An explicit `null` clears a nullable property. Properties omitted from `changes` keep their values.

Response

```json
{"revision":2,"diagnostics":[]}
```

**POST action**

Request for a resource whose provider declares an echo action

```json
{"revision":2,"input":"hello"}
```

Response

```json
{"output":"hello"}
```

**Stale revision response**

```json
{"code":"revisionConflict","message":"The request's deployment revision is no longer current."}
```

| Status | Code | Outcome |
| --- | --- | --- |
| 200 | | Operation completed. Deploy and change include revision and warning diagnostics |
| 400 | `argument` | An invalid argument, path ID or mismatch between the model and request |
| 400 | `invalidDocument` | An unreadable request document or value |
| 400 | `refused` | An undeclared action or a state change the resource does not allow |
| 401 | `credentialRequired` | Required bearer credential is missing |
| 403 | `accessDenied` | Access provider refused the operation |
| 404 | `deploymentMissing` | Tenant, application or resource is missing |
| 409 | `revisionConflict` | Change or action used a stale revision |
| 422 | | Deploy or change returned an error diagnostic and the unchanged revision |
| 422 | Action's error code | An action reported a `ResourceManagerError` |
| 500 | `serverError` | The resource manager could not complete the request |

The listener sends the message of an explicit resource manager refusal. It also reports malformed
documents detected while reading the request or materializing a value. Unexpected failures,
including response serialization failures, use a generic 500 message. Error responses omit
exception types and stacks. The client uses the code and message from the error envelope.

### Limits

- The client refuses segments equal to `.` or `..` and segments containing NUL (`%00`), `#` (`%23`)
  or `?` (`%3F`) before sending. The HTTP/1.1 parser ends the connection if sent any of those
  three escaped characters. The client also refuses `/` in an action verb because the transport
  leaves `%2F` encoded.
- An action whose input type is not a scalar needs a reader. The caller receives
  a 400 `invalidDocument` whose message names the action.
- Envelopes refuse unknown fields. Use a client and a resource manager from the same build.
- The resource manager host has no logger for exceptions converted to 500.
- The listener installs no deadline for an executing request. HTTP/1.1 applies transport limits
  while receiving the request, including a header deadline and a body data-rate limit. The
  resource manager's readiness budget still applies to each resource.

`Web.Hosting` and `Web.Routing` are private project references. A package consumer that enables
HTTP must supply these assemblies and their runtime dependency closure, including the Web root
and Web server assemblies. The hosting package omits the private references from its NuGet
dependencies. Use matching Web packages or an existing runtime distribution that provides the
closure.

## The store

Deployed state is one snapshot per application with the revision, each resource with its definition, its plan
and its children's plans in apply order, and the recorded outputs. Metadata is stored with the resource alongside
its desired properties, and a read returns it with the current revision. Application lists contain only successful deployments,
in the order they were first stored. An application read returns resource IDs and metadata from the stored resources in apply order. The store seam is internal and has one implementation,
which holds the snapshots in memory. A public seam and a durable store are not designed yet.

## Error model

| Failure | Reported as |
| --- | --- |
| A model for a foreign tenant | One `TenantMismatch` error diagnostic with revision zero |
| A rule a definition reports, a missing provider, a nested child, a failed or timed-out reconcile | An error diagnostic on the result with the original revision |
| A release that did not finish | A warning diagnostic; the deploy still succeeds |
| A model that cannot be ordered | `ArgumentException` |
| An application that was never deployed, or a resource that is not in it | `KeyNotFoundException` |
| A stale revision, a change that is not allowed, an undeclared action | `InvalidOperationException` |
| A caller without the permission | `UnauthorizedAccessException` |

Messages come from `src/Properties/ErrorMessages.resx`, generated as `ResourceManagerErrorMessages`.

## Known constraints

- State does not survive a restart.
- A resource whose release did not finish is dropped from the stored state. The warning is the only record of it.
- The HTTP service uses plaintext HTTP/1.1.

## Non-goals

- No provider. Area projects and platform packages supply them.
- No dependency injection container. The builder holds what it composes; a provider that needs the context takes it
  through the `AddProvider` overload with a function.
