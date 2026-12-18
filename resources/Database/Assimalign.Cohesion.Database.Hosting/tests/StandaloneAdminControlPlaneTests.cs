using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Hosting.Internal;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.Web;

using HttpStatusCode = Assimalign.Cohesion.Http.HttpStatusCode;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

public sealed class StandaloneAdminControlPlaneTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Admin: namespaced probes return 404 for remote callers")]
    [InlineData("/cohesion/v1/healthz", "GET")]
    [InlineData("/cohesion/v1/healthz", "HEAD")]
    [InlineData("/cohesion/v1/readyz", "GET")]
    [InlineData("/cohesion/v1/readyz", "HEAD")]
    [InlineData("/cohesion/v1/livez", "GET")]
    [InlineData("/cohesion/v1/livez", "HEAD")]
    public async Task ExecuteAsync_StandaloneRemoteProbeWithForwardedLoopback_ShouldReturnNotFound(string path, string method)
    {
        // Arrange
        await using DatabaseApplication application = DatabaseApplication.CreateBuilder().Build();
        using DatabaseAdminEndpointService service = CreateService(application);
        IWebApplicationPipeline pipeline = service.Pipeline.Build();
        await using var exchange = new DatabaseControlPlaneExchange(
            path, new HttpMethod(method), new IPEndPoint(IPAddress.Parse("192.0.2.10"), 41000));
        exchange.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        exchange.Request.Headers["Forwarded"] = "for=\"[::1]\"";

        // Act
        await pipeline.ExecuteAsync(exchange, CancellationToken.None);

        // Assert
        exchange.Response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        exchange.Response.Body.Length.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Admin: standalone loopback probes retain Database health reports")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task ExecuteAsync_StandaloneLoopbackProbe_ShouldKeepDatabaseReport(string peer)
    {
        // Arrange
        await using DatabaseApplication application = DatabaseApplication.CreateBuilder().Build();
        using DatabaseAdminEndpointService service = CreateService(application);
        IWebApplicationPipeline pipeline = service.Pipeline.Build();
        foreach (string probe in new[] { "healthz", "readyz", "livez" })
        {
            await using var exchange = new DatabaseControlPlaneExchange(
                "/" + probe, HttpMethod.Get, new IPEndPoint(IPAddress.Parse(peer), 41000));

            // Act
            await pipeline.ExecuteAsync(exchange, CancellationToken.None);

            // Assert
            exchange.Response.StatusCode.ShouldBe(probe == "livez" ? HttpStatusCode.Ok : HttpStatusCode.ServiceUnavailable);
            using JsonDocument report = JsonDocument.Parse(((MemoryStream)exchange.Response.Body).ToArray());
            report.RootElement.TryGetProperty("entries", out _).ShouldBeTrue();
            var entries = report.RootElement.GetProperty("entries");
            entries.TryGetProperty("database", out _).ShouldBe(probe != "livez");
            entries.TryGetProperty("database.accepting", out _).ShouldBe(probe != "livez");
            entries.TryGetProperty("database.process", out _).ShouldBe(probe != "readyz");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Admin: standalone bare probes remain open to remote callers")]
    [InlineData("/healthz", 503)]
    [InlineData("/readyz", 503)]
    [InlineData("/livez", 200)]
    public async Task ExecuteAsync_StandaloneRemoteBareProbe_ShouldRemainOpen(string path, int expected)
    {
        // Arrange
        await using DatabaseApplication application = DatabaseApplication.CreateBuilder().Build();
        using DatabaseAdminEndpointService service = CreateService(application);
        IWebApplicationPipeline pipeline = service.Pipeline.Build();
        await using var exchange = new DatabaseControlPlaneExchange(
            path, HttpMethod.Get, new IPEndPoint(IPAddress.Parse("192.0.2.10"), 41000));

        // Act
        await pipeline.ExecuteAsync(exchange, CancellationToken.None);

        // Assert
        exchange.Response.StatusCode.ShouldBe(new HttpStatusCode(expected));
        exchange.Response.Body.Length.ShouldBeGreaterThan(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Admin routes outside the three probes return 404")]
    [InlineData("/cohesion/v1/healthz", "GET")]
    [InlineData("/cohesion/v1/readyz", "GET")]
    [InlineData("/cohesion/v1/livez", "GET")]
    [InlineData("/cohesion/v1", "GET")]
    [InlineData("/cohesion/v1/endpoints", "GET")]
    [InlineData("/cohesion/v1/commands", "GET")]
    [InlineData("/cohesion/v1/commands", "POST")]
    [InlineData("/cohesion/v1/stop", "POST")]
    [InlineData("/cohesion/v1/unknown", "GET")]
    public async Task ExecuteAsync_RetiredControlPlaneRoute_ShouldReturnNotFound(string path, string method)
    {
        // Arrange
        await using DatabaseApplication application = DatabaseApplication.CreateBuilder().Build();
        using DatabaseAdminEndpointService service = CreateService(application);
        IWebApplicationPipeline pipeline = service.Pipeline.Build();
        await using var anonymous = new DatabaseControlPlaneExchange(
            path, new HttpMethod(method), new IPEndPoint(IPAddress.Loopback, 41000));
        await using var credentialed = new DatabaseControlPlaneExchange(
            path, new HttpMethod(method), new IPEndPoint(IPAddress.Loopback, 41001));
        credentialed.Request.Headers["Authorization"] = "Bearer a.b.c";

        // Act
        await pipeline.ExecuteAsync(anonymous, CancellationToken.None);
        await pipeline.ExecuteAsync(credentialed, CancellationToken.None);

        // Assert
        anonymous.Response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        anonymous.Response.Body.Length.ShouldBe(0);
        credentialed.Response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        credentialed.Response.Body.Length.ShouldBe(0);
        application.Context.State.ShouldBe(HostState.Idle);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Admin: an endpoint other than plain http is refused")]
    [InlineData("https://127.0.0.1:8080")]
    [InlineData("tcp://127.0.0.1:8080")]
    public async Task Constructor_NonHttpEndpoint_ShouldRefuse(string endpoint)
    {
        // Arrange
        await using DatabaseApplication application = DatabaseApplication.CreateBuilder().Build();

        // Act / Assert: an https endpoint's certificate came from the retired resource context.
        Should.Throw<InvalidOperationException>(() => new DatabaseAdminEndpointService(new Uri(endpoint), application.Context));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Readiness: remains unavailable until every database server accepts")]
    public async Task Readiness_WhileServerBindIsPending_ShouldRemainUnavailable()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        for (int attempt = 1; ; attempt++)
        {
            Uri endpoint = TestHealthEndpoint.Create();
            var bindStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var accepting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var builder = new DatabaseApplicationBuilder(new DatabaseApplicationOptions());
            await using var engine = new RecordingEngine();
            var server = new ControlledStartServer(engine, bindStarted, accepting);
            engine.AddServer(_ => server);
            builder.AddEngine(engine);
            builder.AddHealthEndpoint(endpoint);
            await using DatabaseApplication application = builder.Build();
            using var client = new System.Net.Http.HttpClient { BaseAddress = endpoint };

            // Act
            Task start = ((IHost)application).StartAsync(cancellation.Token);
            // Health binds before the model server starts. Observe a failed bind immediately.
            Task first = await Task.WhenAny(start, bindStarted.Task).WaitAsync(cancellation.Token);
            if (!await TestHealthEndpoint.TryBindAsync(first, endpoint, attempt)) { continue; }
            bindStarted.Task.IsCompletedSuccessfully.ShouldBeTrue();
            using System.Net.Http.HttpResponseMessage starting = await client.GetAsync("/readyz", cancellation.Token);
            HostState whileStarting = application.Context.State;

            try
            {
                await TestHealthEndpoint.AssertLivenessAsync(client, "Healthy", cancellation.Token);
            }
            finally
            {
                accepting.TrySetResult(true);
                await start;
            }
            using System.Net.Http.HttpResponseMessage started = await client.GetAsync("/readyz", cancellation.Token);
            await TestHealthEndpoint.AssertLivenessAsync(client, "Healthy", cancellation.Token);

            // Assert
            starting.StatusCode.ShouldBe(System.Net.HttpStatusCode.ServiceUnavailable);
            JsonElement.Parse(await starting.Content.ReadAsStringAsync(cancellation.Token))
                .GetProperty("status").GetString().ShouldBe("Unhealthy");
            whileStarting.ShouldBe(HostState.Starting);
            started.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
            JsonElement.Parse(await started.Content.ReadAsStringAsync(cancellation.Token))
                .GetProperty("status").GetString().ShouldBe("Healthy");

            HostState? whileDraining = null;
            server.OnStop = token =>
            {
                whileDraining = application.Context.State;
                return TestHealthEndpoint.AssertLivenessAsync(client, "Healthy", token);
            };
            await ((IHost)application).StopAsync(cancellation.Token);
            whileDraining.ShouldBe(HostState.Stopping);
            return;
        }
    }

    private static DatabaseAdminEndpointService CreateService(DatabaseApplication application)
    {
        return new DatabaseAdminEndpointService(
            new Uri("http://127.0.0.1:8080"),
            application.Context);
    }

    private sealed class ControlledStartServer : DatabaseServer
    {
        private readonly TaskCompletionSource<bool> _bindStarted;
        private readonly TaskCompletionSource<bool> _accepting;

        /// <summary>Initializes a new instance of the <see cref="ControlledStartServer"/> class.</summary>
        /// <param name="engine">The engine the server fronts, which attaches it.</param>
        /// <param name="bindStarted">Completed when the host begins starting the server.</param>
        /// <param name="accepting">Completes the server start once it is set, signalling the server is accepting.</param>
        public ControlledStartServer(
            DatabaseEngine engine,
            TaskCompletionSource<bool> bindStarted,
            TaskCompletionSource<bool> accepting)
            : base(engine)
        {
            _bindStarted = bindStarted;
            _accepting = accepting;
        }

        public override IReadOnlyCollection<DatabaseServerSession> Sessions => [];

        internal Func<CancellationToken, Task>? OnStop { get; set; }

        protected override Task StartCoreAsync(CancellationToken cancellationToken)
        {
            _bindStarted.TrySetResult(true);
            return _accepting.Task.WaitAsync(cancellationToken);
        }

        protected override Task StopCoreAsync(CancellationToken cancellationToken)
            => OnStop?.Invoke(cancellationToken) ?? Task.CompletedTask;
    }
}
