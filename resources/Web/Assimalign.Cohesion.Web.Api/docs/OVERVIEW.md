# Assimalign.Cohesion.Web.Api Overview

`Web.Api` is the endpoint-mapping surface over `Web.Routing`. It offers plain terminal-middleware
mapping and, through the `Assimalign.Cohesion.SourceGeneration.Web` source generator, AOT-safe
typed-delegate parameter binding. Import `Assimalign.Cohesion.Web.Api` for the mapping
extensions, binding attributes and endpoint metadata.

## Typed Endpoints

```csharp
using Assimalign.Cohesion.Web.Api;
using Assimalign.Cohesion.Web.Routing;

builder.Services.AddRouting();   // builder time
app.UseRouting();                // pipeline time

// `id` is bound from the matched route value; the returned user is written as the response.
app.MapGet("/users/{id}", (int id) => store.FindAsync(id));

app.MapPost("/orders", async (Order order, IHttpContext context) =>
{
    // `order` is deserialized from the request body via the serialization registry; `context` is injected.
    context.Response.StatusCode = HttpStatusCode.Created;
});

// `avatar` is the file uploaded under that field name of a multipart/form-data body; `photos` every
// file of a multiple-file field.
app.MapPost("/profiles/{id}/media", async (long id, IHttpFormFile avatar, IReadOnlyList<IHttpFormFile> photos) =>
{
    await using Stream content = avatar.OpenReadStream();
    return await media.SaveAsync(id, avatar.FileName, content, photos);
});
```

A handler can be a lambda or a method group (`app.MapGet("/users/{id}", GetUser)`).

Parameters bind from the request by convention or by explicit attribute:

| Source | Attribute | Notes |
| --- | --- | --- |
| Route value | `[FromRoute]` | Inferred when the name matches a `{token}` in the pattern |
| Query string | `[FromQuery]` | Default for scalars and sequences of scalar values |
| Header | `[FromHeader]` | Explicit only |
| Body | `[FromBody]` | Default for complex parameters; one per handler |
| Form field | `[FromForm]` | Per-field scalars; the first value when a field repeats in either encoding |
| Uploaded file | `[FromForm]` (optional) | `IHttpFormFile` (by field name), `IHttpFormFile[]` / `IReadOnlyList<IHttpFormFile>` / `IReadOnlyCollection<IHttpFormFile>` / `IEnumerable<IHttpFormFile>` (every file under the name), `IHttpFormFileCollection` (every file) |
| `IHttpContext` | — | Injected directly |
| `IHttpRequest` / `IHttpResponse` | — | Injected as `context.Request` / `context.Response` |
| `CancellationToken` | — | Bound from `RequestCancelled` |
| `IHttpFeature` types | — | Resolved from `context.Features` |

A repeated query key supplies every value in order to `T[]`, `List<T>`, `IEnumerable<T>`,
`IReadOnlyList<T>`, `IReadOnlyCollection<T>`, `IList<T>` or `ICollection<T>` when `T` is a supported
scalar. For example, `(string[] tag)` receives `["one", "", "two"]` from
`?tag=one&tag=&tag=two`, while `(string tag)` reads `"one"`. Missing collections are empty;
invalid elements produce 400, and empty nullable value-type elements become null. Write `[FromBody]`
when a collection should be read from the request body.

Repeated form fields also bind their first value for scalar `[FromForm]` parameters, whether the
body is multipart or urlencoded. For example, `qty=5&qty=7` binds `int qty` as `5`; a multipart body
with the same two `qty` fields does too. Read the parsed form collection to access every occurrence.

Unparseable or missing-required scalars, and a missing required file, produce a 400 problem+json (with
an `errors` extension naming the parameter); a form over an Http.Forms size limit produces 413 and a
malformed form 400; an unsupported body Content-Type produces 415; a malformed body produces 400. A body
type the registered resolver has no contract for, or an application with no serialization registry,
is the server's fault, not the client's: `HttpContentSerializationException` reaches the exception
boundary (a 500), as it does for a returned value.

## Validation

When the application references `Assimalign.Cohesion.Web.Validation` (every `Sdk.Web` application does,
through `App.Web`) and registers validators with `AddValidation`, a typed endpoint validates the
request-body model it binds before the handler runs, and answers an invalid one with 400
problem+json and an `errors` map keyed by member path. `DisableValidation()` opts an endpoint or a
group out. `Web.Api` itself takes no validation dependency; see that package's OVERVIEW.

## Return Values

A handler that returns a value — directly, or through `Task<T>` or `ValueTask<T>` — has it written as
the response. There are no result types: a handler that needs control of the response sets it on
`IHttpContext`.

| The handler returns | The response |
| --- | --- |
| Nothing (`void`, `Task`, `ValueTask`) | Whatever the handler wrote |
| A `string` | The text as UTF-8, `text/plain; charset=utf-8` unless the handler set a `Content-Type` |
| `null` | No body; `204 No Content` unless the handler set another status |
| Any other value | Serialized through the content-serialization registry for the request's `Accept`, with `Vary: Accept`; `406` when nothing registered is acceptable |

The status is 200 unless the handler set one: `context.Response.StatusCode = HttpStatusCode.Created;
return order;` answers 201 with the order. A serialized type needs a contract in the registered
resolver (`[JsonSerializable(typeof(Order))]` on the application's `JsonSerializerContext`); a missing
contract or registry throws `HttpContentSerializationException` to the exception boundary (a 500), never
a reflection fallback.

## Compile-Time Diagnostics

A handler the source generator cannot bind fails the build with a `COHWEB` error that says what to
write instead, rather than throwing when the endpoint is mapped: a delegate instance in place of a
lambda (COHWEB0001), a return type an endpoint cannot write such as a `Stream` or `async void`
(COHWEB0002), a parameter that cannot be bound (COHWEB0003), two request bodies (COHWEB0004), a body
with form fields or files (COHWEB0005), a delegate type generated code cannot name (COHWEB0006), and a body or
serialized return without `Web.Serialization` referenced (COHWEB0007). The table is in
[DESIGN.md](DESIGN.md#compile-time-diagnostics-1059).

## Endpoint Metadata and Groups

Every `Map*` returns the mapped route's `IRouterRouteBuilder`, so per-endpoint policies attach where
the endpoint is mapped. Groups hold typed endpoints too, and group metadata reaches every child
whenever it is attached:

```csharp
app.MapGet("/users/{id:int}", async (int id, IHttpContext context) => { /* ... */ })
   .WithName("user")                       // link generation
   .WithMetadata(new AuditMetadata("pii")); // any metadata item

IRouterGroupBuilder api = app.MapGroup("api/{tenant}");
api.MapGet("orders/{id:int}", async (string tenant, int id, IHttpContext context) => { /* ... */ });
api.RequireHost("api.example.com");        // applies to every endpoint in the group
```

A group endpoint binds a parameter its own template does not name from the route value first (the
group prefix supplies `tenant` above), then from the query string.

## Endpoint Descriptions

Every typed endpoint also describes itself, for documentation adapters such as the OpenAPI adapter:
an `EndpointParameterMetadata` per request-bound parameter (name, source, CLR type, required) and
`EndpointResponseMetadata` for its responses (status, the written CLR type, `text/plain` for a string,
and a `204` when the result may be `null`). Read them from a built route, or from the matched endpoint
during a request:

```csharp
foreach (IRouterRoute route in router.Routes)
{
    IReadOnlyList<EndpointParameterMetadata> parameters = route.Metadata.GetOrderedMetadata<EndpointParameterMetadata>();
    IReadOnlyList<EndpointResponseMetadata> responses = route.Metadata.GetOrderedMetadata<EndpointResponseMetadata>();
    // parameters[0]: Name "id", Source Route, Type typeof(long), IsRequired true
    // responses[0]:  StatusCode 200, Type typeof(Order), ContentType null (negotiated)
}

// Describe another response the handler can answer; it composes with the generated ones.
app.MapGet("/orders/{id}", (long id) => orders.Get(id))
   .WithMetadata(new EndpointResponseMetadata(HttpStatusCode.NotFound));
```

The types are `typeof(...)` values written by the source generator, so a schema comes from the
application's source-generated `JsonTypeInfo`, never from reflection.

Four convention verbs curate the description on a route or a whole group, without depending on any
documentation format: `WithTags` (tags compose, group first), `WithSummary` and `WithDescription` (the
most specific wins), and `ExcludeFromDescription`. The OpenAPI adapter, `Assimalign.Cohesion.Web.OpenApi`
(a NuGet package), maps them onto operation tags, summaries and descriptions:

```csharp
IRouterGroupBuilder orders = app.MapGroup("orders").WithTags("orders");
orders.MapGet("{id:long}", (long id) => store.Find(id))
      .WithSummary("Gets an order")
      .WithDescription("Returns the order with the given identifier.");
app.MapGet("/internal/cache", () => "cleared").ExcludeFromDescription();
```

## Wiring

- **Sdk.Web applications** receive the generator through App.Web and the interceptor namespace
  opt-in through Sdk.Web. When Web.Api is also referenced directly, its `buildTransitive` targets file
  removes the package's duplicate generator before compilation, including design-time builds.
  App.Web's copy wins because it matches the application's framework reference assemblies.
  See [The Source Generator](DESIGN.md#the-source-generator) for the guard's selection rules.
- **NuGet consumers** reference `Assimalign.Cohesion.Web.Api` directly. The package carries the
  generator under `analyzers/dotnet/cs/` and its `buildTransitive` props appends
  `Assimalign.Cohesion.Web.Api.Generated` to `InterceptorsNamespaces`. Analyzers do not flow
  transitively, so depending on another package that references Web.Api is insufficient. The guard
  leaves the package's generator in place when it is the only copy.
- **In-repo and test projects** add
  `<CohesionAnalyzerReference Include="Assimalign.Cohesion.SourceGeneration.Web" />` and allow-list
  the namespace with
  `<InterceptorsNamespaces>$(InterceptorsNamespaces);Assimalign.Cohesion.Web.Api.Generated</InterceptorsNamespaces>`.
- Body binding and serialized return values need `Web.Serialization` (`AddJsonSerialization(...)` with
  the application's source-generated `JsonSerializerContext`); form binding needs `Http.Forms`. Both
  are carried by the `App.Web` shared framework.
- File uploads honor the Http.Forms limits of the exchange's form feature (`HttpFormOptions`): install
  `new HttpFormFeature(context.Request, options)` in a middleware ahead of the endpoint to change them.
- Form-bound endpoints (form fields or files) require antiforgery when the application references
  `Assimalign.Cohesion.Web.Antiforgery` (every `Sdk.Web` application does): register
  `AddAntiforgery(...)` and `UseAntiforgery()` after `UseRouting()`, or opt an endpoint out with
  `.DisableAntiforgery()`. Without the middleware those endpoints fail at dispatch.

Transport integration tests consume duplex byte pipes through `IDuplexConnection` and HTTP connections through `IHttpConnection`. Their listeners use `AcceptAsync`; HTTP/3 stream fixtures use `IMultiplexedConnectionStream`. These contract names do not alter this package's request/response behavior.
