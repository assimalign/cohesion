# Assimalign.Cohesion.Http.InterimResponses — Design

Interim (`1xx`) responses are a response-side capability, not protocol machinery,
so they ship as their own feature package that plugs into the transport through
the generic `IHttpExchangeInterceptor` seam — the same way
`Assimalign.Cohesion.Http.Streaming` plugs into response writing and
`Assimalign.Cohesion.Http.ProtocolUpgrade` plugs into connection takeover. Neither
the protocol core nor the transport (`Assimalign.Cohesion.Http.Connections`)
depends on this package.

## Why a separate package

An earlier revision baked an `IHttpInterimResponseFeature` into the protocol core
(`Assimalign.Cohesion.Http`) and had the transport install it on every exchange.
That coupled three layers to one capability and broke the repository convention
that HTTP features live in their own packages behind the interceptor seam. This
package removes that coupling, mirroring the streaming/upgrade split:

- **The core** owns only the generic `IHttpExchangeInterceptor` seam and the single
  generic exchange-control surface, `IHttpExchangeControl`, surfaced as
  `HttpExchangeInterceptorResponseContext.Control`. Interim writes are two members of that
  one contract (`CanWriteInterimResponse` / `WriteInterimResponseAsync`) rather
  than a per-capability contract of their own, so this feature added no core
  abstraction. The core has no interim *feature* type.
- **The transport** owns the per-version wire emission — an HTTP/1.1 status line,
  an HTTP/2 HEADERS block, an HTTP/3 QPACK field section, each with no body and no
  `Content-Length` — behind its internal per-protocol `IHttpExchangeControl`
  implementations it exposes through the interceptor context. It has no interim
  *feature* type.
- **This package** owns the typed `IHttpInterimResponseFeature`, the interceptor
  that installs it, and the ergonomic accessors. It depends only on the core.

Interim responses are therefore **opt-in**: a host enables them by registering
`new HttpInterimResponseInterceptor()` on the transport's response
interceptors. Where it is not registered, the transport uses its normal response
path with zero interim overhead (the exchange control is created only when at
least one response interceptor is registered).

## How it works

1. A host adds `new HttpInterimResponseInterceptor()` to
   `HttpConnectionListenerOptions.Interceptors`.
2. Per exchange, the transport creates its per-protocol exchange control and runs
   the registered response interceptors, exposing it as
   `HttpExchangeInterceptorResponseContext.Control`.
3. `HttpInterimResponseInterceptor.BeforeResponse` wraps the required control in an
   `HttpInterimResponseFeature` and installs it on `context.Features` for every exchange.
   The feature checks `CanWriteInterimResponse` each time the handler asks about support.
4. The handler resolves it — `context.InterimResponse`,
   `context.SendEarlyHintsAsync(...)`, or `context.SendContinueAsync()` — and emits
   one or more interim responses ahead of the final response.

## Contract and boundaries

- **`IsInterimResponseSupported`** reflects the exchange control's
  `CanWriteInterimResponse`: `true` while the final response has not started, then
  `false` once the head is committed (a streamed body started, or an HTTP/1.1
  connection was taken over). It is the report-don't-throw discoverability path —
  a caller checks it and never provokes an exception for an unsupported state.
- **`SendInterimResponseAsync`** forwards to the control's
  `WriteInterimResponseAsync`, which validates the status (`1xx`, not `101` — `101 Switching Protocols` belongs to
  `Http.ProtocolUpgrade`) and rejects an emission after the final response has
  started. The convenience `SendEarlyHintsAsync` / `SendContinueAsync` extensions
  no-op (return `false`) when the feature is absent or unsupported, so a handler
  can call them unconditionally.
- Interim responses carry no body; the transport writes no `Content-Length`. HTTP/2
  and HTTP/3 peers may receive several before the final response.

## Not in scope here

- **The automatic `Expect: 100-continue` handshake.** That is a wire-level interop
  concern the transport handles unconditionally on HTTP/1.1, HTTP/2 and HTTP/3 (it
  solicits the body with `100 Continue` at its first read, so a withholding client does
  not deadlock; HTTP/2 and HTTP/3 since #1385), independent of this package. See the
  transport's `docs/DESIGN.md`.
- **The `1xx`-as-final-status guard.** Rejecting a `1xx` set as the final
  `Response.StatusCode` is enforced in the transport's response write paths, not
  here.
- **Per-version wire framing.** Owned by the transport behind the control.

## AOT posture

No reflection or runtime code generation. The feature is a thin forwarder over the
exchange control; the extensions build a small `HttpHeaderCollection` for the
`Link` fields. Builds clean under the trim/AOT analyzers.

## Public interceptor and breaking changes since 10.0.0-preview.1 (#1465)

`HttpInterimResponseInterceptor` is the public sealed implementation of the existing
`IHttpExchangeInterceptor` contract through `HttpExchangeInterceptor`. Decision 59 introduced a private constructor
and a parameterless static factory returning the concrete type.
The interface remains the contract for listener registration and custom interceptors. Feature
implementations remain internal. This is the factory-to-implementation convention approved by
owner decision 59.
Owner decision 61, 2026-10-15 amends that creation shape to a public parameterless constructor
with no `Create()`, a source and binary break for callers of the intervening factory.

The `v10.0.0-preview.1` tag shipped `HttpInterimResponses.CreateInterceptor()` returning
`IHttpExchangeInterceptor`. That static factory class is removed. Consumers must replace the call
with `new HttpInterimResponseInterceptor()` and rebuild. Removing the old type and method is a
**source- and binary-breaking change**, accepted during previews on decision 15's terms.
Assignments to `IHttpExchangeInterceptor` continue to work after the call is renamed. The
interceptor's registration order, scopes, feature installation, and request/response behavior
are unchanged.
