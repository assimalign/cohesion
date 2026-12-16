using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.SecretStore.Hosting.Internal;

using HttpStatusCode = Assimalign.Cohesion.Http.HttpStatusCode;

namespace Assimalign.Cohesion.SecretStore.Hosting.Tests;

/// <summary>
/// Verifies how SecretStore routes requests from loopback and remote peers.
/// </summary>
public sealed class StandaloneLoopbackGateTests
{
    /// <summary>
    /// Verifies that the host rejects remote peers before dispatching a versioned request.
    /// </summary>
    /// <param name="path">The requested path in the API namespace.</param>
    /// <param name="method">The HTTP method to send.</param>
    /// <returns>A task that completes when the response has been checked.</returns>
    [Theory(DisplayName = "Cohesion Test [SecretStore.Hosting] - Standalone: non-loopback peers cannot reach namespaced routes")]
    [InlineData("/cohesion/v1", "GET")]
    [InlineData("/cohesion/v1/endpoints", "GET")]
    [InlineData("/cohesion/v1/secrets", "GET")]
    [InlineData("/cohesion/v1/certificates", "GET")]
    [InlineData("/cohesion/v1/unknown", "GET")]
    public async Task InvokeAsync_StandaloneNonLoopbackCaller_ShouldForbidNamespacedRoute(string path, string method)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        using IDisposable scope = SecretStoreTestHost.EnterEnvironment();
        await using SecretStoreApplication application = CreateStandaloneBuilder(directory.Path).Build();
        SecretsEndpointService endpoint = application.Context.HostedServices.OfType<SecretsEndpointService>().Single();
        await using var exchange = new TestHttpExchange(path, new HttpMethod(method),
            new IPEndPoint(IPAddress.Parse("192.0.2.10"), 50000));

        // Act
        await endpoint.InvokeAsync(exchange, _ => throw new InvalidOperationException("Namespaced routes are terminal."));

        // Assert
        exchange.Response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        exchange.Response.Body.Length.ShouldBe(0);
        exchange.Response.Headers.ContainsKey(HttpHeaderKey.WWWAuthenticate).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [SecretStore.Hosting] - Standalone: only exact loopback transport addresses are accepted")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task InvokeAsync_StandaloneLoopbackCaller_ShouldServeEndpoints(string address)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        using IDisposable scope = SecretStoreTestHost.EnterEnvironment();
        await using SecretStoreApplication application = CreateStandaloneBuilder(directory.Path).Build();
        SecretsEndpointService endpoint = application.Context.HostedServices.OfType<SecretsEndpointService>().Single();
        await using var exchange = new TestHttpExchange("/cohesion/v1/endpoints", HttpMethod.Get,
            new IPEndPoint(IPAddress.Parse(address), 50000));

        // Act
        await endpoint.InvokeAsync(exchange, _ => throw new InvalidOperationException("Namespaced routes are terminal."));

        // Assert
        exchange.Response.StatusCode.ShouldBe(HttpStatusCode.Ok);
        exchange.Response.Body.Length.ShouldBeGreaterThan(0);
    }

    [Theory(DisplayName = "Cohesion Test [SecretStore.Hosting] - Standalone: unknown, non-IP, and non-loopback peers fail closed")]
    [InlineData(null)]
    [InlineData("localhost")]
    [InlineData("127.0.0.2")]
    [InlineData("::ffff:127.0.0.2")]
    [InlineData("::ffff:192.0.2.10")]
    [InlineData("2001:db8::1")]
    public async Task InvokeAsync_StandaloneInvalidPeer_ShouldForbid(string? address)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        using IDisposable scope = SecretStoreTestHost.EnterEnvironment();
        await using SecretStoreApplication application = CreateStandaloneBuilder(directory.Path).Build();
        SecretsEndpointService endpoint = application.Context.HostedServices.OfType<SecretsEndpointService>().Single();
        EndPoint? remote = address is null ? null : IPAddress.TryParse(address, out IPAddress? ip)
            ? new IPEndPoint(ip, 50000) : new DnsEndPoint(address, 50000);
        await using var exchange = new TestHttpExchange("/cohesion/v1/endpoints", HttpMethod.Get, remote);

        // Act
        await endpoint.InvokeAsync(exchange, _ => throw new InvalidOperationException("Namespaced routes are terminal."));

        // Assert
        exchange.Response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact(DisplayName = "Cohesion Test [SecretStore.Hosting] - Standalone: forwarded loopback headers cannot bypass the prefixed route boundary")]
    public async Task InvokeAsync_StandaloneForwardedLoopbackSpoof_ShouldForbid()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        using IDisposable scope = SecretStoreTestHost.EnterEnvironment();
        await using SecretStoreApplication application = SecretStoreTestHost.CreateBuilder(
            new Uri("http://127.0.0.1:8443/store"), directory.Path).Build();
        SecretsEndpointService endpoint = application.Context.HostedServices.OfType<SecretsEndpointService>().Single();
        await using var exchange = new TestHttpExchange("/store/cohesion/v1/endpoints", HttpMethod.Get,
            new IPEndPoint(IPAddress.Parse("192.0.2.10"), 50000));
        exchange.Request.Headers[new HttpHeaderKey("X-Forwarded-For")] = "127.0.0.1";
        exchange.Request.Headers[new HttpHeaderKey("Forwarded")] = "for=\"[::1]\"";

        // Act
        await endpoint.InvokeAsync(exchange, _ => throw new InvalidOperationException("Namespaced routes are terminal."));

        // Assert
        exchange.Response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// Verifies that even a loopback peer can reach health probes only at their bare paths.
    /// </summary>
    /// <param name="path">The bare probe path.</param>
    /// <param name="method">The HTTP method to send.</param>
    /// <param name="status">The expected probe status before the host starts.</param>
    /// <returns>A task that completes when both responses have been checked.</returns>
    [Theory(DisplayName = "Cohesion Test [SecretStore.Hosting] - Standalone: health probes match only bare paths")]
    [InlineData("/healthz", "GET", 200)]
    [InlineData("/healthz", "HEAD", 200)]
    [InlineData("/readyz", "GET", 503)]
    [InlineData("/readyz", "HEAD", 503)]
    [InlineData("/livez", "GET", 200)]
    [InlineData("/livez", "HEAD", 200)]
    public async Task InvokeAsync_LoopbackHealthProbe_ShouldMatchOnlyBarePath(string path, string method, int status)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        using IDisposable scope = SecretStoreTestHost.EnterEnvironment();
        await using SecretStoreApplication application = CreateStandaloneBuilder(directory.Path).Build();
        SecretsEndpointService endpoint = application.Context.HostedServices.OfType<SecretsEndpointService>().Single();
        var peer = new IPEndPoint(IPAddress.Loopback, 50000);
        var requestMethod = new HttpMethod(method);
        await using var bare = new TestHttpExchange(path, requestMethod, peer);
        await using var namespaced = new TestHttpExchange("/cohesion/v1" + path, requestMethod, peer);

        // Act
        await endpoint.InvokeAsync(bare, _ => throw new InvalidOperationException("Health routes are terminal."));
        await endpoint.InvokeAsync(namespaced, _ => throw new InvalidOperationException("Namespaced routes are terminal."));

        // Assert
        bare.Response.StatusCode.ShouldBe(new HttpStatusCode(status));
        namespaced.Response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        namespaced.Response.Body.Length.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [SecretStore.Hosting] - Standalone: bare probes remain available to remote callers")]
    [InlineData("/healthz", 200)]
    [InlineData("/readyz", 503)]
    [InlineData("/livez", 200)]
    public async Task InvokeAsync_StandaloneRemoteBareProbe_ShouldPreserveHealthResponse(string path, int status)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        using IDisposable scope = SecretStoreTestHost.EnterEnvironment();
        await using SecretStoreApplication application = CreateStandaloneBuilder(directory.Path).Build();
        SecretsEndpointService endpoint = application.Context.HostedServices.OfType<SecretsEndpointService>().Single();
        await using var exchange = new TestHttpExchange(path, HttpMethod.Get,
            new IPEndPoint(IPAddress.Parse("192.0.2.10"), 50000));

        // Act
        await endpoint.InvokeAsync(exchange, _ => throw new InvalidOperationException("Health routes are terminal."));

        // Assert
        exchange.Response.StatusCode.ShouldBe(new HttpStatusCode(status));
        exchange.Response.Body.Length.ShouldBeGreaterThan(0);
    }

    private static SecretStoreApplicationBuilder CreateStandaloneBuilder(string dataPath) =>
        SecretStoreTestHost.CreateBuilder(new Uri("http://127.0.0.1:8443"), dataPath);
}
