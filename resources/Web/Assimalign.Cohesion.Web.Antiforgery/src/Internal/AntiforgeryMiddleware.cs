using System;
using System.IO;
using System.Threading.Tasks;

using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.Web.Routing;
using Assimalign.Cohesion.Web.Server;

namespace Assimalign.Cohesion.Web.Antiforgery.Internal;

/// <summary>
/// The antiforgery middleware: validates an unsafe-method request to an endpoint whose
/// <see cref="AntiforgeryMetadata"/> requires it, answers a failed validation with
/// <c>400 Bad Request</c> as <c>application/problem+json</c>, and otherwise acknowledges the endpoint and
/// calls <c>next</c>.
/// </summary>
/// <remarks>
/// <para>
/// The endpoint comes from the route match <c>UseRouting</c> publishes before this middleware runs, so
/// the middleware belongs after <c>UseRouting</c>. Registered ahead of it, the middleware sees no
/// endpoint and acknowledges none, and routing's dispatch fails an endpoint that requires validation
/// rather than running it unprotected (<see cref="IRouteMiddlewareMetadata"/>). The candidate endpoint of
/// a CORS preflight never runs for the preflight, so it is neither validated nor acknowledged.
/// </para>
/// <para>
/// Validation uses the exchange's antiforgery service (<c>context.Antiforgery</c>): the one
/// <c>AddAntiforgery</c> registered, unless a middleware replaced it for the exchange, so the service
/// that validates is always the one handlers mint with. The token header is consulted before the body:
/// the form is read only when the request carries no token header and has a form content type, so an
/// endpoint that streams its body keeps it when the client sends the token in the header.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("AntiforgeryMiddleware")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class AntiforgeryMiddleware : IWebApplicationMiddleware
{
    /// <summary>
    /// The pipeline verb the middleware acknowledges on the endpoint, and the one
    /// <see cref="AntiforgeryMetadata.RequiredMiddleware"/> names.
    /// </summary>
    internal const string Verb = "UseAntiforgery";

    private const string rejectionDetail = "The antiforgery token was missing or invalid.";
    private const string tooLargeDetail = "The request form exceeds a configured size limit, so its antiforgery token could not be read.";

    private readonly AntiforgeryFeature _registration;

    public AntiforgeryMiddleware(AntiforgeryFeature registration)
    {
        ArgumentNullException.ThrowIfNull(registration);

        _registration = registration;
    }

    public async Task InvokeAsync(IHttpContext context, WebApplicationMiddleware next)
    {
        if (context.GetRouteMatch() is { IsPreflight: false } endpoint)
        {
            if (endpoint.Metadata.GetMetadata<AntiforgeryMetadata>() is { RequiresValidation: true }
                && !IsExempt(context.Request.Method)
                && await ValidateAsync(context).ConfigureAwait(false) is { } rejection)
            {
                // Answer the request here; the endpoint does not run.
                AntiforgeryEventSource.Log.RequestRejected(context, rejection.Reason, rejection.Status, rejection.TokenLocation);
                await RejectAsync(context, rejection.Status, rejection.Reason).ConfigureAwait(false);
                return;
            }

            // Acknowledge every endpoint this middleware processed, with or without a requirement of its
            // own: a safe-method request to a protected endpoint passed, and routing checks every metadata
            // item that names this middleware.
            context.AcknowledgeEndpointMiddleware(Verb);
        }

        await next.Invoke(context).ConfigureAwait(false);
    }

    // Validates the request's token pair: null when the request may proceed, otherwise the status it is
    // rejected with and its diagnostic classification.
    private async Task<(HttpStatusCode Status, string Reason, string TokenLocation)?> ValidateAsync(IHttpContext context)
    {
        IHttpRequest request = context.Request;

        bool hasHeaderToken = HasHeaderToken(request);
        bool readForm = !hasHeaderToken && HasFormContentType(request);
        // Match the validator's parsed-form-first precedence without reading the body for a header.
        string tokenLocation = HasFormToken(request) ? "Form" : hasHeaderToken ? "Header" : readForm ? "Form" : "None";

        if (readForm)
        {
            try
            {
                // Parses and caches the form on the exchange, so a form-bound endpoint binds from the same
                // parse instead of reading a consumed body. The catch filters leave latched transport
                // faults to their owner rather than reporting another antiforgery rejection.
                await context.ReadFormAsync(context.RequestCancelled).ConfigureAwait(false);
            }
            catch (InvalidDataException exception) when (context.Features.Get<IWebClientFaultFeature>()?.StatusCode is null
                && exception.InnerException is HttpFormLimitExceededException)
            {
                // A form over a configured Http.Forms limit is answered as the endpoint's own form binding
                // answers it, 413 Content Too Large (RFC 9110 §15.5.14): the client must send less, whatever
                // its token.
                return (HttpStatusCode.RequestEntityTooLarge, "FormTooLarge", tokenLocation);
            }
            catch (InvalidDataException) when (context.Features.Get<IWebClientFaultFeature>()?.StatusCode is null)
            {
                // A malformed body carries no token the server can verify.
                return (HttpStatusCode.BadRequest, "FormMalformed", tokenLocation);
            }
        }

        IHttpAntiforgery antiforgery = context.Antiforgery ?? _registration.Antiforgery;
        return await antiforgery.IsRequestValidAsync(context).ConfigureAwait(false)
            ? null
            : (HttpStatusCode.BadRequest, "TokenInvalid", tokenLocation);
    }

    private bool HasFormToken(IHttpRequest request)
    {
        IHttpFormCollection form = request.Form;
        return form.Count > 0
            && form.TryGetValue(_registration.Options.FormFieldName, out HttpQueryValue token)
            && !string.IsNullOrEmpty(token.Value);
    }

    private bool HasHeaderToken(IHttpRequest request)
    {
        return request.Headers.TryGetValue(_registration.Options.HeaderName.Value, out HttpHeaderValue token)
            && !string.IsNullOrEmpty(token.Value);
    }

    private static bool HasFormContentType(IHttpRequest request)
    {
        return request.Headers.TryGetValue(HttpHeaderKey.ContentType, out HttpHeaderValue value)
            && HttpMediaType.TryParse(value.Value, out HttpMediaType contentType)
            && (HttpMediaType.FormUrlEncoded.Includes(contentType) || HttpMediaType.MultipartFormData.Includes(contentType));
    }

    // The exempt set is the antiforgery service's own: the bodiless safe methods (RFC 9110 §9.2.1). QUERY is
    // safe (RFC 10008) but carries a body, which is the vector antiforgery defends, so it is validated like
    // POST. Checking it here keeps an exempt request's body unread; the service applies the same set.
    private static bool IsExempt(HttpMethod method)
    {
        return method == HttpMethod.Get
            || method == HttpMethod.Head
            || method == HttpMethod.Options
            || method == HttpMethod.Trace;
    }

    private static async Task RejectAsync(IHttpContext context, HttpStatusCode status, string reason)
    {
        // The check runs before next, so the head is normally still writable. A middleware ahead of this
        // one may already have committed it, though, and then the status can no longer be set: abort the
        // exchange at the protocol layer instead, so the endpoint still does not run.
        if (context.Features.Get<IHttpResponseStreamingFeature>() is { HasStarted: true })
        {
            AntiforgeryEventSource.Log.RejectionAborted(context, reason);
            await context.CancelAsync().ConfigureAwait(false);
            return;
        }

        string detail = status == HttpStatusCode.RequestEntityTooLarge ? tooLargeDetail : rejectionDetail;
        ProblemDetails problem = ProblemDetails.FromStatus(status, detail);
        await context.Response.WriteProblemDetailsAsync(problem, context.RequestCancelled).ConfigureAwait(false);
    }

    private sealed class DebugView
    {
        public DebugView(AntiforgeryMiddleware value)
        {
        }
    }
}
