using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Http;

/// <summary>
/// A base class for <see cref="IHttpExchangeInterceptor"/> implementations that override only
/// the lifecycle hooks they need.
/// </summary>
/// <remarks>
/// <para>
/// The transport calls the hooks through <see cref="IHttpExchangeInterceptor"/>. By default,
/// <see cref="AfterRequestBody"/> returns the incoming stream unchanged, the asynchronous hooks
/// complete immediately, and the other hooks do nothing.
/// </para>
/// <para>
/// <see cref="Scopes"/> defaults to <see cref="HttpInterceptorScopes.All"/> — always correct,
/// never fastest. An implementation that participates in only one phase should narrow it
/// (<see cref="HttpInterceptorScopes.Request"/> or <see cref="HttpInterceptorScopes.Response"/>)
/// so the transport skips it entirely on the other phase and its zero-cost fast paths are
/// preserved: a request-only interceptor must never be the reason a response sink and exchange
/// control are constructed. One that needs its response hooks for some exchanges only declares
/// <see cref="HttpInterceptorScopes.Request"/> and adds itself to those exchanges from a
/// request-parse hook (<see cref="HttpExchangeInterceptorRequestContext.AddResponseInterceptor"/>).
/// </para>
/// <para>
/// The synchronous parse-path hooks must stay CPU-only. The <see cref="ValueTask"/> send-path
/// hooks may await. Instances are shared across all connections and requests and must be
/// stateless (see <see cref="IHttpExchangeInterceptor"/>).
/// </para>
/// </remarks>
public abstract class HttpExchangeInterceptor : IHttpExchangeInterceptor
{
    /// <inheritdoc />
    public virtual HttpInterceptorScopes Scopes => HttpInterceptorScopes.All;

    /// <inheritdoc />
    public virtual void AfterRequestHead(HttpExchangeInterceptorRequestContext context)
    {
    }

    /// <inheritdoc />
    public virtual void BeforeRequestBody(HttpExchangeInterceptorRequestContext context)
    {
    }

    /// <inheritdoc />
    public virtual Stream AfterRequestBody(HttpExchangeInterceptorRequestContext context, Stream body)
    {
        return body;
    }

    /// <inheritdoc />
    public virtual void BeforeResponse(HttpExchangeInterceptorResponseContext context)
    {
    }

    /// <inheritdoc />
    public virtual ValueTask BeforeResponseHeadAsync(HttpExchangeInterceptorResponseContext context, CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public virtual ValueTask AfterResponseAsync(HttpExchangeInterceptorResponseContext context, CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }
}
