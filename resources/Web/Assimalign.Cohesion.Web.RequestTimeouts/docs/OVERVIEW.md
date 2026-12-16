# Assimalign.Cohesion.Web.RequestTimeouts — Overview

Request-timeout policies for the Cohesion Web pipeline. Cohesion's protocol core already ships
the right primitive — the per-exchange, transport-aware cancel (`IHttpContext.RequestCancelled` +
`Cancel`/`CancelAsync`, from #703) — but nothing armed it: a slow handler ran forever. This
package is the policy layer that arms it.

## What it does

- **Global default policy** — configured where the middleware is registered,
  `builder.Services.AddRequestTimeouts(timeouts => ...)`, and applied to every request the middleware
  that `UseRequestTimeouts()` places sees.
- **Per-endpoint policies** — a sealed `RequestTimeoutMetadata` carrier attached to a route's
  endpoint-metadata bag (the #150 seam) overrides the default, resolved last-wins from the
  endpoint `UseRouting` publishes. An endpoint can also opt out entirely via
  `RequestTimeoutMetadata.Disabled`.
- **Expiry → cancellation** — the middleware hands downstream a context whose
  `RequestCancelled` is a linked token that trips on expiry, so handlers, the endpoint the
  pipeline terminal runs, and anything else awaiting the request token unwind cooperatively.
- **Expiry → response** — when the response has not started, the timed-out request is answered
  imperatively with the policy's status (504 `Gateway Timeout` by default), optionally an
  RFC 9457 `application/problem+json` payload (via `Web.ProblemDetails`), or a fully custom
  `WriteResponse` handler. When the response *has* started (streamed head already committed),
  the exchange is aborted cleanly at the protocol layer instead (`IHttpContext.CancelAsync`).
- **Per-exchange control** — an `IRequestTimeoutFeature` on the feature collection lets a
  handler `Disable()` or re-arm (`SetTimeout`) its own exchange, mirroring ASP.NET's
  `DisableRequestTimeout`.
- **Debugger suspension** — enforcement is suspended while a debugger is attached (mirrors
  ASP.NET; opt out via `RequestTimeoutOptions.SuspendWhenDebuggerAttached`).
- **TimeProvider-based** — timers measure against `RequestTimeoutOptions.TimeProvider`
  (`TimeProvider.System` by default), so expiry is deterministic under a test clock.

## Usage

Configuration lives on the `Add` verb only ("Add configures, Use places"). `UseRequestTimeouts()`
takes no arguments: it places the middleware `AddRequestTimeouts` registered, or one with the
defaults (no global timeout) when the application registered none.

```csharp
using Assimalign.Cohesion.Web.Api;
using Assimalign.Cohesion.Web.Hosting;
using Assimalign.Cohesion.Web.RequestTimeouts;
using Assimalign.Cohesion.Web.Routing;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Services.AddRouting();

// Global default: every request gets 30 seconds, answered with 504 when it runs out.
builder.Services.AddRequestTimeouts(timeouts => timeouts.Options.DefaultPolicy = new RequestTimeoutPolicy
{
    Timeout = TimeSpan.FromSeconds(30),
    WriteProblemDetails = true,                  // optional: an RFC 9457 problem+json payload
});

WebApplication application = builder.Build();
IRouterBuilder routes = application.UseRouting();

// Place it AFTER UseRouting, so the middleware reads the published endpoint's policy.
application.UseRequestTimeouts();

// Per-endpoint override / disable where the endpoint is mapped (a route group takes the same verbs).
application.MapGet("/report", handler).WithRequestTimeout(TimeSpan.FromMinutes(2));
application.MapGet("/stream", streamHandler).DisableRequestTimeout();

// The verbs append RequestTimeoutMetadata; attaching it through the route's metadata is equivalent.
routes.Map(new Route(HttpMethod.Get, "/export", exportHandler,
    new RouterRouteMetadataCollection(new RequestTimeoutMetadata(TimeSpan.FromMinutes(5)))));
```

Placed ahead of `UseRouting`, the global default still governs every request, but no endpoint
is known when the middleware runs: an endpoint whose metadata carries a timeout fails with
`InvalidOperationException` when it is dispatched, instead of running unbounded.

There is no `TimeSpan` shortcut for the global default: set `Options.DefaultPolicy` to a
`RequestTimeoutPolicy`, as ASP.NET Core's `AddRequestTimeouts` does. When the application registers
the middleware more than once, the last registration wins.

## Public surface

| Type | Role |
| --- | --- |
| `RequestTimeoutPolicy` | The policy value: `Timeout` (null = disabled), `StatusCode` (default 504), `WriteProblemDetails`, `WriteResponse` |
| `RequestTimeoutMetadata` | Sealed endpoint-metadata carrier for a policy; `Disabled` opts an endpoint out. Names `UseRequestTimeouts` as required middleware (`IRouteMiddlewareMetadata`) when it carries a timeout |
| `RequestTimeoutsBuilder` | What `builder.Services.AddRequestTimeouts(timeouts => ...)` configures: `Options`, and `Build()`, which snapshots them into the middleware |
| `RequestTimeoutOptions` | Middleware options: `DefaultPolicy`, `TimeProvider`, `SuspendWhenDebuggerAttached` |
| `IRequestTimeoutFeature` | Per-exchange feature: `Token`, `Disable()`, `SetTimeout(TimeSpan)` |
| `WebApplicationExtensions` | `UseRequestTimeouts()`, which places the registered middleware |
| `RequestTimeoutRouteConventionExtensions` | `WithRequestTimeout(TimeSpan)`, `WithRequestTimeout(RequestTimeoutPolicy)` and `DisableRequestTimeout()` on a mapped route or a route group |

## Dependencies

`Assimalign.Cohesion.Web` (pipeline seams) · `Assimalign.Cohesion.Web.Routing` (published route
match, endpoint metadata, dispatch acknowledgement) · `Assimalign.Cohesion.Web.ProblemDetails` (timeout payload) ·
`Assimalign.Cohesion.Http.Streaming` (response-started probe) · `Assimalign.Cohesion.Web.Server` (request id and client-fault contracts). Per the Web-area dependency rule
it references no hosting module, holds no DI/configuration/logging state, and is delivered to
applications through the `App.Web` shared framework.

Design rationale — including why expiry does **not** trip the transport cancel while the
response is writable — lives in [DESIGN.md](DESIGN.md).

## Diagnostics

Enable `Assimalign.Cohesion.Web.RequestTimeouts` for throttled timeout warnings and Verbose
notifications when handlers complete despite expiry. The source exposes exact timeout and
ignored-timeout totals and correlates events with the request id. Transport data-rate faults
remain separate. See [Diagnostics](DESIGN.md#diagnostics) for payloads and counters.
