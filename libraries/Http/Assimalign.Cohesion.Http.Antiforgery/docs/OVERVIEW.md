# HTTP antiforgery

`Assimalign.Cohesion.Http.Antiforgery` creates and validates signed cookie and
request-token pairs for cross-site request forgery protection. The public sealed
`HttpAntiforgery` implements `IHttpAntiforgery`. Create it with either
`HttpAntiforgery.Create(options)` or `HttpAntiforgery.Create(configure)` and share
it across the application's requests; its constructor is private. Both overloads
return `HttpAntiforgery`, which can be used through `IHttpAntiforgery`.
`GetAndStoreTokens(context)` issues the pair; `IsRequestValidAsync(context)`
checks a submitted pair.

The package reads the cookie through Http.Cookies and the request token from
the already-parsed Http.Forms collection. Both multipart and URL-encoded forms use the first
occurrence of the configured form-token field. If it is absent or empty, the configured request
header supplies the token. An invalid nonempty first form token fails validation. Later values
are ignored.

See [DESIGN](DESIGN.md) for token protection, dependency direction, and Web
pipeline integration.

## Configured field names

`options.HeaderName = "X-CSRF-TOKEN"` converts to `HttpFieldName`. Invalid RFC 9110 field names,
pseudo-headers and `default` are refused at assignment. Use `options.HeaderName.Value` when passing
the name to a raw request-header collection.
