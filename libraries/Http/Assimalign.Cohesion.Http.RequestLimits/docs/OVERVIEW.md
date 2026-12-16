# Assimalign.Cohesion.Http.RequestLimits — Overview

The request-limits feature lets middleware and endpoints read and adjust the request body-size
cap and the minimum request and response data rates for one exchange. The transport enforces
the limits on HTTP/1.1, HTTP/2 and HTTP/3.

- **Dependencies.** This package references only `Assimalign.Cohesion.Http`. The server transport
  (`Assimalign.Cohesion.Http.Connections`) invokes the interceptor through the core
  `IHttpExchangeInterceptor` contract.
- **Registration.** Web.Hosting installs `new HttpRequestLimitsInterceptor()` by default. It
  registers one object under `Assimalign.Cohesion.Http.RequestLimits` for all three limits.
  A listener that needs only the cap can use `new HttpMaxRequestBodySizeInterceptor()` to
  register the standalone feature under `Assimalign.Cohesion.Http.MaxRequestBodySize`.
- **Reading the cap.** With either interceptor, endpoints and middleware can use
  `context.MaxRequestBodySize` or `context.Features.Get<IHttpMaxRequestBodySizeFeature>()`.
  The cap can be adjusted while the feature's `IsReadOnly` is false.
- **Request rate.** The combined feature implements `IHttpMinRequestBodyDataRateFeature`.
  For a client-streaming call with long pauses, set `context.MinRequestBodyDataRate!.MinDataRate = null`
  before reading the body to disable the minimum rate for that request alone.
- **Response rate.** The combined feature also implements `IHttpMinResponseDataRateFeature`.
  For a reader that pauses for long stretches, set `context.MinResponseDataRate!.MinDataRate = null`
  before writing the response to disable the slow-read check for that response.

See [DESIGN.md](DESIGN.md) for feature identity, the write-through model and transport integration.
