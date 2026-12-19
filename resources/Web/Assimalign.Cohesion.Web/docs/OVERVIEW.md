# Assimalign.Cohesion.Web — Overview

The Web area root: the pipeline and composition abstractions every Web library builds
against. It holds base contracts and composition seams only, and declares no `IHttpFeature`
contract (owner decision 33, #1379).

## Scope

- **Application/builder contracts** — `IWebApplication`, `IWebApplicationBuilder`,
  `IWebApplicationContext`, and the server seam `IWebApplicationServer`.
- **The middleware-first pipeline** — `IWebApplicationPipeline`,
  `IWebApplicationPipelineBuilder`, `IWebApplicationMiddleware`, and the
  `WebApplicationMiddleware` delegate.
- **Composition verbs** — `WebApplicationExtensions` over `IWebApplicationPipelineBuilder`: the
  inline `Use(...)` adapter, the `UseWhen(predicate, segment)` segment that rejoins the pipeline,
  and `Run(terminal)` terminal middleware (#1056).

Each import brings the corresponding pipeline contracts and helpers into scope.

| Namespace | Examples |
|---|---|
| `Assimalign.Cohesion.Web` | `IWebApplicationServer`, `Use`, `UseWhen`, `Run` |
| `Assimalign.Cohesion.Web.Routing` | `IRouterEndpointFeature`, `WebApplicationTerminal`, `IRouterPathBaseFeature`, `Map(path, branch)`, `MapWhen`, `GetPathBase()`, `GetEffectivePath()` |
| `Assimalign.Cohesion.Web.Server` | `WebApplicationServer`, `IWebRequestIdFeature`, `IWebResponseCompletionFeature`, `IWebServerDrainFeature` |
| `Assimalign.Cohesion.Web.Api` | `MapGet`, `MapPost`, `FromQueryAttribute`, `EndpointParameterMetadata` |
| `Assimalign.Cohesion.Web.Forms` | `UseForms` |

Feature libraries (`Assimalign.Cohesion.Web.<Feature>`) reference this root and ship their
registration verbs as `builder.Services.Add<Feature>` component integrations (#1380) and their
`Use<Feature>` pipeline verbs against `IWebApplicationPipelineBuilder`; the runtime module
(`Assimalign.Cohesion.Web.Hosting`) implements the contracts. The build-enforced
hosting-isolation rule that keeps those two directions apart is documented in
`resources/Web/README.md`.

## Dependencies

`Assimalign.Cohesion.Http`. The root references no `Assimalign.Cohesion.Hosting*`
library. Applications register background work through
`builder.Services.AddSingleton<IHostService>(...)` in `Web.Hosting`. The root
has no DI, configuration, or logging reference, and it absorbs no
feature models, so referencing it never drags a feature surface along.

## Usage

Applications rarely reference this package directly: `Sdk.Web` delivers the whole
family through the `App.Web` shared framework, and feature verbs (for example
`UseRouting` from `Web.Routing` or `UseForwardedHeaders` from `Web.ForwardedHeaders`)
compose against the `IWebApplicationBuilder`/`IWebApplicationPipelineBuilder` seams
defined here. Design detail: [DESIGN.md](DESIGN.md).
