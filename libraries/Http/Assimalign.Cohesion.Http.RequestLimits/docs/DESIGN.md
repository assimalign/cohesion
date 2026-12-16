# Assimalign.Cohesion.Http.RequestLimits — Design

Per-request limit features for the Cohesion HTTP server: the typed max-request-body-size feature, the
typed minimum request-body data-rate feature (#1383), and the typed minimum response data-rate feature
(#1384). The package owns the feature contracts and their implementation and references only core
`Assimalign.Cohesion.Http` — the transport never references this package.

## Why this package exists (seams vs. features)

Core HTTP and the feature packages have different responsibilities.

- **Seams** — generic extensibility infrastructure with no opinion about any one capability:
  `IHttpFeature`, `IHttpFeatureCollection`, and now `IHttpExchangeInterceptor` +
  `HttpExchangeInterceptorRequestContext`. These belong in core, exactly like the shared wire rules in
  `HttpFieldNormalization`.
- **Features** — concrete capabilities: extended CONNECT, sessions, cookies, forms, and
  per-request body-size limiting. These belong in their own packages that reference only core.

The repo encodes this taxonomy elsewhere too: feature packages such as
`Assimalign.Cohesion.Http.ProtocolUpgrade` and `Assimalign.Cohesion.Http.InterimResponses` own their
contracts, and the transport never references them. (A transport never needs a feature contract in core:
it publishes connection facts as facets on its connection info (the TLS handshake, which `Http.Tls`
reads), or offers wire mechanisms through `IHttpExchangeControl`, as the extended CONNECT tunnel
has been since #1368; see core Http DESIGN.) The enforcement itself —
the wire-level cap with 413 semantics — is *not* a feature and stays transport-owned in
`Http.Connections` (`HttpConnectionListenerLimits.MaxRequestBodySize`): the security guarantee must hold
with zero optional packages installed.

## How it works

### Feature identity

Register one of the two stateless interceptors on the listener. Its `AfterRequestHead` hook
attaches one feature to each exchange. The key identifies the set of limits the feature exposes.

| Interceptor | Feature name | Limits |
| --- | --- | --- |
| `HttpRequestLimitsInterceptor` | `Assimalign.Cohesion.Http.RequestLimits` | Request body-size cap, minimum request-body rate and minimum response rate |
| `HttpMaxRequestBodySizeInterceptor` | `Assimalign.Cohesion.Http.MaxRequestBodySize` | Request body-size cap only |

`HttpRequestLimitsFeature` implements all three contracts on one object. The collection stores it
in one slot, so `Get<IHttpMaxRequestBodySizeFeature>()`, `Get<IHttpMinRequestBodyDataRateFeature>()`
and `Get<IHttpMinResponseDataRateFeature>()` resolve to the same instance. The web host counts
one slot for the limits when sizing its feature collection (#1381).

The standalone `HttpMaxRequestBodySizeFeature` implements only `IHttpMaxRequestBodySizeFeature`.
Middleware that needs the cap can use `context.MaxRequestBodySize` or
`context.Features.Get<IHttpMaxRequestBodySizeFeature>()` with either registration.

### The request body-size cap

Both implementations expose a **write-through view over the parse context**.

- `MaxRequestBodySize` reads and writes `HttpExchangeInterceptorRequestContext.MaxRequestBodySize` —
  the very value the transport enforces. There is no second source of truth.
- `IsReadOnly` delegates to the context's transport-owned freeze flag
  (`IsMaxRequestBodySizeReadOnly`). The transport freezes the knob when it starts consuming the
  body. On HTTP/1.1 (#810) and HTTP/3 (#1066) that is the **first read of the streamed body**:
  the request is dispatched at head and the body read lazily, so the writable window spans the
  head hooks, the `BeforeRequestBody` hooks, *and* every middleware / endpoint that runs before the
  body is read — which is what makes the middleware-visible pre-read override real. (On HTTP/2 the
  pipeline still freezes before the body is exposed, so its `BeforeRequestBody` hooks observe the
  frozen value.) Because the feature holds no frozen copy of its own, that per-version timing
  is invisible to this package and to feature consumers: the contract ("adjust before the body is
  read; observe any time") is stable while the transport's definition of "read" evolves.

The transport keeps the context alive until the request body is consumed (documented on
`HttpExchangeInterceptorRequestContext`), so the view never dangles.

### The minimum request-body data rate (#1383)

`IHttpMinRequestBodyDataRateFeature` is the same kind of view over the context's
`MinRequestBodyDataRate`: `MinDataRate` (an `HttpMinDataRate`, `null` = no rate) reads and writes the
knob the transport enforces, and `IsReadOnly` delegates to `IsMinRequestBodyDataRateReadOnly`. Every
transport seeds the knob from its listener's `MinRequestBodyDataRate` and freezes it at the first read
of the request body, on HTTP/2 too, where the body-size knob froze at dispatch. An endpoint whose request
body legitimately idles (a client-streaming or duplex call, a telemetry upload that sends a message now
and then) sets it to `null` before it reads; an endpoint that needs a stricter rate raises it. Every
other request keeps the listener's rate, so the slow-body defence stays on for them. Kestrel's
`IHttpMinRequestBodyDataRateFeature`, which gRPC disables on streaming calls, is the model.

### The minimum response data rate (#1384)

`IHttpMinResponseDataRateFeature` views the context's `MinResponseDataRate`, the slow-read defence's
knob: a peer that withholds flow-control credit or reads below it is reclaimed and the exchange
cancelled. The transport freezes it at the response's first write, independently of the request-body
knobs, so an endpoint whose reader legitimately pauses for long stretches sets it to `null` (or a
lower rate) before it starts its response. Kestrel's `IHttpMinResponseDataRateFeature` is the model.

### Why a typed seam here, rather than an Items-key bridge

An `Items`-key bridge — the transport publishes a convention-named `IHttpContext.Items` value with
**no shared symbol**, and a package interprets it (what extended CONNECT used before its tunnel) — is
the right shape for one-way publication of an immutable value after parse. This package needs three
things such a bridge cannot express:

1. **Mutation with enforcement coupling** — the feature must write a value the transport then
   enforces mid-parse, not merely read one it published.
2. **Pre-dispatch attachment** — the feature must exist on `Features` before the first
   middleware runs, without the transport knowing the feature type.
3. **Stream wrapping** — returning a replacement body stream has no Items-key analogue.

Those three are exactly the `IHttpExchangeInterceptor` surface, which is why the escalation to a
compile-time shared seam (in core, shared by all future parse-time features) is justified. A
capability that only needs one-way post-parse publication can still use an `Items` key.

## Ordering and defaults

Register the chosen interceptor before any interceptor that needs the limits. Its
`AfterRequestHead` hook makes the feature available to later hooks on HTTP/1.1, HTTP/2 and
HTTP/3. `WebApplicationServerBuilder` registers `new HttpRequestLimitsInterceptor()` as the
first default in Web.Hosting's `IHttpExchangeInterceptor` service registrations. A raw listener
with no interceptors allocates neither an interceptor context nor a limits feature.

## Transport integration

1. **Feature registration.** The public interceptors implement `IHttpExchangeInterceptor`
   through `HttpExchangeInterceptor`. This package exposes the contracts in the
   `Assimalign.Cohesion.Http` namespace and keeps both feature implementations internal.
2. **Transport enforcement.** `Http.Connections` seeds the limit values on the parse context
   and leaves feature registration to the interceptors.
   `HttpConnectionListenerOptions.Interceptors` is snapshotted to an array when the
   listener is constructed (post-construction registrations are inert — no racing the accept
   loops); each transport builds one `HttpExchangeInterceptorRequestContext` per request (read-only
   `Headers` view via `AsReadOnly()`), runs `AfterRequestHead` hooks after the head is assembled,
   freezes the knob (h2 right after those hooks; h1 and h3 at the first body read), runs
   `BeforeRequestBody` hooks (skipped for CONNECT; on h1 they precede the
   automatic `Expect: 100-continue` solicitation), chains `AfterRequestBody` hooks over the
   materialized stream, and flows the hook-populated feature collection into the exchange through
   the context constructors' `features` parameters. On h1 the
   parser does this inline and enforces whatever cap remains (413); on h2/h3 the shared
   `HttpRequestInterceptorPipeline` does it at the context-construction site: h2 enforces the
   frozen value the pipeline returns (413), and h3's lazy body enforces the cap the way h1's does
   (413 — see "Protocol coverage"). `HttpRequestRejectedException` is caught ahead of the
   wire-failure classifier and answered with the protocol-appropriate wire behavior (h1 minimal
   status response + close; h2 `RST_STREAM(CANCEL)`; h3 stream abort). Zero registered interceptors
   keeps the exact pre-seam fast path (no context, no feature, no hook dispatch).
3. **Tests.** The transport suite exercises the seam with local doubles on all three protocols
   (h1: attach / cap-raise / cap-lower / wrap / reject / freeze / read-only headers / CONNECT skip
   / snapshot inertness; h2 + h3: attach / wrap / reject → RST_STREAM/stream-abort / freeze /
   read-only headers / CONNECT skip / empty-body / fast path; h2: cap-lower → 413 and cap-raise;
   h3: the h1-style freeze-at-first-read, cap-raise, and cap-lower → 413). It also checks that
   the default interceptors expose all three contracts on one object. This package's tests
   cover both feature names, typed lookup, write-through behavior and independent freeze flags.

## Protocol coverage (honest gaps)

- **Feature visibility.** On every protocol (#819), the first middleware can read all three
  limits with the combined interceptor, or just the cap with the body-size interceptor.
- **Cap *enforcement* covers all three protocols.** HTTP/1.1 and HTTP/3 (#1066) dispatch a
  request at its head and read the body lazily, and their body streams enforce whatever cap the
  feature holds at the first read (413). HTTP/2 dispatches a request at header completion
  (`Http2Stream.CreateContextAsync` runs at the frame pump's END_HEADERS dispatch, so
  `AfterRequestHead` hooks run before the application observes any body octet) and enforces the
  cap as frozen after those hooks (#1048): a declared `content-length` over it is answered `413`
  before the request is dispatched, and a body that grows past it is answered on receipt — `413`
  when the response has not started, a stream reset when it has. A hook that lowers the cap
  therefore rejects an oversized body on every protocol; one that raises it admits the larger
  body.
- **The middleware-visible pre-read override window is live on HTTP/1.1 (#810) and HTTP/3
  (#1066).** Both transports stream the request body and freeze the cap at the first body read, so
  middleware and endpoints — not just head-hook interceptors — can adjust `MaxRequestBodySize`
  through this feature before the body is read, and the transport enforces whatever value remains
  (413). The h2 pipeline freezes the knob at dispatch, so on HTTP/2 the feature is read-only from
  the first middleware onward and only head hooks can adjust the cap; opening the same window
  there is later work.
- **Data rates.** The transport enforces both minimum rates on all three versions (#1085, #1384).
  With the combined feature, middleware can adjust the request-body rate until the first body
  read and the response rate until the first response write, including on HTTP/2.

## AOT posture

`HttpFeatureCollection` looks up names by ordinal string comparison and scans entries for
typed lookups. Neither path needs reflection or code generation. The interceptor uses interface
dispatch and allocates one feature per request.

## Non-goals

- **Enforcement.** The wire-level cap and its 413 semantics are transport-owned
  (the per-registration `Http1Limits` / `Http2Limits` / `Http3Limits`); this package only observes
  and adjusts the per-request value.
- **Other limit knobs (request line, header count/size, timeouts).** Those are connection-wide
  policy on the per-version listener limits with no per-request story; they gain typed features here only if
  a real per-request consumer appears.
- **Client-side limits.** This is a server-side surface.
