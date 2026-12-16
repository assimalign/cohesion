using Assimalign.Cohesion.Http.Internal;

namespace Assimalign.Cohesion.Http;

/// <summary>
/// Attaches every per-request limit feature this package provides, as one write-through
/// <see cref="HttpRequestLimitsFeature"/> over the parse context's knobs, on every exchange's head hook.
/// </summary>
/// <remarks>
/// Stateless: one instance serves every connection and request on the listener; all per-request state
/// lives in the feature attached to the exchange. No body hook is needed: each read-only lifecycle
/// delegates to the context's transport-owned freeze flags.
/// </remarks>
public sealed class HttpRequestLimitsInterceptor : HttpExchangeInterceptor
{
    /// <summary>
    /// Creates an interceptor that registers one feature under <c>Assimalign.Cohesion.Http.RequestLimits</c>
    /// for each exchange. The feature implements <see cref="IHttpMaxRequestBodySizeFeature"/>,
    /// <see cref="IHttpMinRequestBodyDataRateFeature"/> and <see cref="IHttpMinResponseDataRateFeature"/>.
    /// </summary>
    /// <remarks>
    /// Register one limits interceptor per listener. Use <see cref="HttpMaxRequestBodySizeInterceptor"/>
    /// when only the body-size cap is needed.
    /// </remarks>
    public HttpRequestLimitsInterceptor()
    {
    }

    /// <inheritdoc />
    public override HttpInterceptorScopes Scopes => HttpInterceptorScopes.Request;

    /// <inheritdoc />
    public override void AfterRequestHead(HttpExchangeInterceptorRequestContext context)
    {
        context.Features.Set(new HttpRequestLimitsFeature(context));
    }
}
