# Assimalign.Cohesion.Web.Forms — Overview

Import `Assimalign.Cohesion.Web.Forms` to parse URL-encoded and multipart forms before
handlers run. `UseForms()` reuses an existing `IHttpFormFeature` or installs the default
one from `Http.Forms`. Downstream middleware can then read `context.Request.Form`
synchronously.

```csharp
using Assimalign.Cohesion.Web;
using Assimalign.Cohesion.Web.Forms;

static void Configure(IWebApplicationPipelineBuilder pipeline)
{
    pipeline.UseForms();
}
```

Place `UseForms()` after request limits and before middleware that reads the form.
If only a few handlers need forms, those handlers can call
`context.ReadFormAsync(context.RequestCancelled)` directly.

The middleware uses the Web pipeline and the server's request ID and client fault features.
It writes a problem response through `Web.ProblemDetails` for malformed forms (400) and
forms over a configured limit (413). It checks `Http.Streaming` for a committed response
and leaves transport faults to the server. See [DESIGN.md](DESIGN.md) for error handling
and diagnostics.
