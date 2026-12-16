# Assimalign.Cohesion.Http.RequestLimits

`HttpRequestLimitsInterceptor` exposes the request body-size cap and minimum request and
response data rates on one feature per exchange. For the cap alone, use
`HttpMaxRequestBodySizeInterceptor`. The transport enforces the limits in both cases.

- `docs/OVERVIEW.md` — purpose, dependencies, usage
- `docs/DESIGN.md` — design rationale and transport integration
