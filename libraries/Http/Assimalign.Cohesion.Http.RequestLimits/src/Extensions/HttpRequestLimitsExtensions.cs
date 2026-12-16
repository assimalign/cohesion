using System;

namespace Assimalign.Cohesion.Http;

/// <summary>
/// Surfaces the per-request limit features for the current exchange.
/// </summary>
public static class HttpRequestLimitsExtensions
{
    extension(IHttpContext context)
    {
        /// <summary>
        /// Gets the body-size cap feature provided by <see cref="HttpRequestLimitsInterceptor"/>
        /// or <see cref="HttpMaxRequestBodySizeInterceptor"/>, or <see langword="null"/> if the
        /// exchange has no <see cref="IHttpMaxRequestBodySizeFeature"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
        public IHttpMaxRequestBodySizeFeature? MaxRequestBodySize
        {
            get
            {
                ArgumentNullException.ThrowIfNull(context);
                return context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            }
        }

        /// <summary>
        /// Gets the minimum request-body data-rate feature for this exchange, or <see langword="null"/>
        /// when the request-limits interceptor (<see cref="HttpRequestLimitsInterceptor()"/>) is not
        /// registered on the server.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
        public IHttpMinRequestBodyDataRateFeature? MinRequestBodyDataRate
        {
            get
            {
                ArgumentNullException.ThrowIfNull(context);
                return context.Features.Get<IHttpMinRequestBodyDataRateFeature>();
            }
        }

        /// <summary>
        /// Gets the minimum response data-rate feature for this exchange, or <see langword="null"/> when
        /// the request-limits interceptor (<see cref="HttpRequestLimitsInterceptor()"/>) is not
        /// registered on the server.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
        public IHttpMinResponseDataRateFeature? MinResponseDataRate
        {
            get
            {
                ArgumentNullException.ThrowIfNull(context);
                return context.Features.Get<IHttpMinResponseDataRateFeature>();
            }
        }
    }
}
