using Assimalign.Cohesion.Http.Internal;

namespace Assimalign.Cohesion.Http;

/// <summary>
/// Attaches a per-request <see cref="IHttpMaxRequestBodySizeFeature"/> — a write-through view
/// over the parse context's body-size knob — on every exchange's head hook.
/// </summary>
/// <remarks>
/// Stateless: one instance serves every connection and request on the listener; all per-request
/// state lives in the feature attached to the exchange. No body hook is needed — the feature's
/// read-only lifecycle delegates to the context's transport-owned freeze flag rather than being
/// copied at a fixed point in the parse.
/// </remarks>
public sealed class HttpMaxRequestBodySizeInterceptor : HttpExchangeInterceptor
{
    /// <summary>
    /// Creates an interceptor that registers only the <see cref="IHttpMaxRequestBodySizeFeature"/>
    /// under <c>Assimalign.Cohesion.Http.MaxRequestBodySize</c> for each exchange.
    /// </summary>
    /// <remarks>
    /// Use <see cref="HttpRequestLimitsInterceptor"/> when the request and response data rates
    /// are also needed. It includes the body-size cap.
    /// </remarks>
    public HttpMaxRequestBodySizeInterceptor()
    {
    }

    /// <inheritdoc />
    public override HttpInterceptorScopes Scopes => HttpInterceptorScopes.Request;

    /// <inheritdoc />
    public override void AfterRequestHead(HttpExchangeInterceptorRequestContext context)
    {
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(new HttpMaxRequestBodySizeFeature(context));
    }
}
