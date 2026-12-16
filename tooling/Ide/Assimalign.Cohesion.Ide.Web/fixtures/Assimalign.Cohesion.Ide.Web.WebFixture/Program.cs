using System;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Connections.Security;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.Http.Connections;
using Assimalign.Cohesion.Web;
using Assimalign.Cohesion.Web.Api;
using Assimalign.Cohesion.Web.Hosting;
using Assimalign.Cohesion.Web.OpenApi;
using Assimalign.Cohesion.Web.Routing;

var builder = WebApplication.CreateBuilder(args);
using var certificate = Array.IndexOf(args, "--https=true") >= 0
    ? CreateCertificate(Array.IndexOf(args, "--expired=true") >= 0) : null;
builder.Server.UseServer(options =>
{
    options.UseHttp1(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
    if (certificate is not null)
    {
        options.UseHttps(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            new TlsServerOptions { AuthenticationOptions = { ServerCertificate = certificate } });
    }
});
builder.Services.AddRouting();
bool openApi = Array.IndexOf(args, "--openapi=true") >= 0;
if (openApi)
{
    builder.Services.AddOpenApi();
}

await using var app = builder.Build();
if (Array.IndexOf(args, "--fail-document=true") >= 0)
{
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.ToString() == "/openapi/v1.json")
        {
            context.Response.StatusCode = Assimalign.Cohesion.Http.HttpStatusCode.ServiceUnavailable;
            return;
        }
        await next.Invoke(context);
    });
}
var routes = app.UseRouting();
routes.Map([HttpMethod.Get], "/orders", new RouterRouteHandler(async context =>
{
    context.Response.Headers[HttpHeaderKey.ContentType] = "application/json";
    await context.Response.Body.WriteAsync("""[{"id":42,"item":"Coffee","quantity":2}]"""u8.ToArray(), context.RequestCancelled);
})).WithName("listOrders").WithTags("Orders").WithSummary("List orders");

routes.Map([HttpMethod.Get], "/orders/{id:int}", new RouterRouteHandler(async context =>
{
    context.TryGetRouteValues(out var values);
    context.Response.Headers[HttpHeaderKey.ContentType] = "text/plain; charset=utf-8";
    await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes($"Order {values!["id"]}"), context.RequestCancelled);
})).WithName("getOrder").WithTags("Orders").WithSummary("Find an order");

routes.Map([HttpMethod.Post], "/echo", new RouterRouteHandler(async context =>
{
    context.Response.Headers[HttpHeaderKey.ContentType] = "application/json";
    await context.Request.Body.CopyToAsync(context.Response.Body, context.RequestCancelled);
})).WithSummary("Echo JSON");

if (openApi)
{
    app.MapOpenApi();
    if (Array.IndexOf(args, "--yaml=true") >= 0) { app.MapOpenApi("/docs/orders.yml"); }
}

await ((IHost)app).StartAsync(CancellationToken.None);
Console.WriteLine("READY");
await Console.In.ReadLineAsync();
await ((IHost)app).StopAsync(CancellationToken.None);

static X509Certificate2 CreateCertificate(bool expired)
{
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest("CN=fixture.invalid", key, HashAlgorithmName.SHA256);
    var now = DateTimeOffset.UtcNow;
    using var certificate = request.CreateSelfSigned(now.AddDays(-2), now.AddDays(expired ? -1 : 1));
    // Schannel needs a certificate with a persisted key for server authentication.
    return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), password: null);
}
