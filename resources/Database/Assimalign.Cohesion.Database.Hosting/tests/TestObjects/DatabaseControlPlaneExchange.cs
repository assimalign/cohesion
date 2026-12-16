using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Http;

using HttpStatusCode = Assimalign.Cohesion.Http.HttpStatusCode;
using HttpVersion = Assimalign.Cohesion.Http.HttpVersion;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

internal sealed class DatabaseControlPlaneExchange : IHttpContext
{
    internal DatabaseControlPlaneExchange(string path, HttpMethod method, EndPoint? remoteEndPoint)
    {
        Request = new RequestData(this, path, method);
        Response = new ResponseData(this);
        ConnectionInfo = new HttpConnectionInfo(remoteEndPoint: remoteEndPoint);
    }

    public HttpVersion Version => HttpVersion.Http11;
    public IHttpRequest Request { get; }
    public IHttpResponse Response { get; }
    public IHttpConnectionInfo ConnectionInfo { get; }
    public IHttpFeatureCollection Features { get; } = new HttpFeatureCollection();
    public IDictionary<string, object?> Items { get; } = new Dictionary<string, object?>();
    public CancellationToken RequestCancelled => CancellationToken.None;
    public void Cancel() { }
    public Task CancelAsync() => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await Request.Body.DisposeAsync();
        await Response.Body.DisposeAsync();
    }

    private sealed class RequestData : IHttpRequest
    {
        internal RequestData(IHttpContext context, string path, HttpMethod method)
        {
            HttpContext = context;
            Path = new HttpPath(path);
            Method = method;
        }

        public HttpHost Host => new("localhost");
        public HttpPath Path { get; }
        public HttpMethod Method { get; }
        public HttpScheme Scheme => HttpScheme.Http;
        public IHttpQueryCollection Query { get; } = new HttpQueryCollection();
        public IHttpHeaderCollection Headers { get; } = new HttpHeaderCollection();
        /// <inheritdoc />
        public IHttpTrailerCollection Trailers => HttpTrailerCollection.Unsupported;
        public IHttpContext HttpContext { get; }
        public Stream Body { get; } = new MemoryStream();
    }

    private sealed class ResponseData : IHttpResponse
    {
        internal ResponseData(IHttpContext context)
        {
            HttpContext = context;
        }

        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.Ok;
        public IHttpHeaderCollection Headers { get; } = new HttpHeaderCollection();
        /// <inheritdoc />
        public IHttpTrailerCollection Trailers => HttpTrailerCollection.Unsupported;
        public IHttpContext HttpContext { get; }
        public Stream Body { get; set; } = new MemoryStream();
    }
}
