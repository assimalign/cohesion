using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Hosting.Internal;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

public sealed class DatabaseHealthEndpointTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Health: database conditions affect readiness only")]
    [InlineData("healthy", "Healthy", "engineCount", "1")]
    [InlineData("offline", "Unhealthy", "engine.0.offlineDatabases", "paused")]
    [InlineData("failed open", "Unhealthy", "engine.0.failedOpenDatabases", "stored")]
    [InlineData("maintenance failure", "Degraded", "engine.0.provisioning.0.failureCode", "TEST001")]
    [InlineData("provisioning", "Degraded", "engine.0.provisioning.0.state", "Running")]
    [InlineData("provisioning failed", "Degraded", "engine.0.provisioning.0.failureCode", "TEST002")]
    [InlineData("throwing inventory", "Unhealthy", null, null)]
    [InlineData("zero engines", "Healthy", "engineCount", "0")]
    public async Task AddHealthEndpoint_WithDatabaseConditions_ShouldKeepProcessHealthy(
        string condition, string expectedStatus, string? dataKey, string? dataValue)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = new RecordingEngine("facts");
        await using var database = new HealthDatabase(engine);
        engine.Instances = [database];
        switch (condition)
        {
            case "offline":
                engine.Offline = [database.Name];
                break;
            case "failed open":
                await Should.ThrowAsync<NotSupportedException>(() => engine.OpenDatabaseAsync("stored", guard.Token).AsTask());
                engine.FailedOpens.ShouldHaveSingleItem();
                break;
            case "maintenance failure":
                database.ReportMaintenanceFailure();
                break;
            case "provisioning":
            case "provisioning failed":
                database.Provision(failed: condition == "provisioning failed");
                break;
            case "throwing inventory":
                engine.InventoryException = new IOException("Cannot read /private/paused.db");
                break;
        }

        for (int attempt = 1; ; attempt++)
        {
            Uri endpoint = TestHealthEndpoint.Create();
            var builder = DatabaseApplication.CreateBuilder();
            builder.Options.ReopenOfflineDatabases = false;
            if (condition != "zero engines") { builder.AddEngine(engine); }
            builder.AddHealthEndpoint(endpoint);
            await using var application = builder.Build(guard.Token);
            if (!await TestHealthEndpoint.TryBindAsync(((IHost)application).StartAsync(guard.Token), endpoint, attempt)) { continue; }
            using var client = new HttpClient { BaseAddress = endpoint };

            // Act / Assert
            foreach (string path in new[] { "/healthz", "/readyz" })
            {
                var entries = await TestHealthEndpoint.ReadEntriesAsync(client, path, expectedStatus, guard.Token);
                var aggregate = entries.GetProperty("database");
                aggregate.GetProperty("status").GetString().ShouldBe(expectedStatus);
                entries.GetProperty("database.accepting").GetProperty("status").GetString().ShouldBe("Healthy");
                if (dataKey is null)
                {
                    aggregate.GetProperty("description").GetString().ShouldBe("The check threw an exception.");
                }
                else
                {
                    aggregate.GetProperty("data").GetProperty(dataKey).ToString().ShouldBe(dataValue);
                }
            }
            int reads = engine.OfflineReads;
            await TestHealthEndpoint.AssertLivenessAsync(client, "Healthy", guard.Token);
            engine.OfflineReads.ShouldBe(reads);
            return;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Liveness: a failed or disposed outer host needs a restart")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Liveness_WithFailedOrDisposedHost_ShouldReportOnlyProcessFailure(bool failStart)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var failure = new IOException("Cannot open /private/orders.db");
        await using var engine = new RecordingEngine("orders");
        engine.AddServer(owner => new RecordingServer([], engine: owner) { StartException = failStart ? failure : null });
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine);
        await using var application = builder.Build(guard.Token);
        IHost host = application;

        // Keep a real admin listener outside the host's rollback and disposal order.
        for (int attempt = 1; ; attempt++)
        {
            Uri endpoint = TestHealthEndpoint.Create();
            await using var listener = new DatabaseAdminEndpointService(endpoint, application.Context);
            if (!await TestHealthEndpoint.TryBindAsync(listener.StartAsync(guard.Token), endpoint, attempt)) { continue; }
            using var client = new HttpClient { BaseAddress = endpoint };
            await TestHealthEndpoint.AssertLivenessAsync(client, "Healthy", guard.Token);

            // Act
            if (failStart)
            {
                (await Should.ThrowAsync<IOException>(() => host.StartAsync(guard.Token))).ShouldBeSameAs(failure);
                application.Context.State.ShouldBe(HostState.Failed);
            }
            else
            {
                await host.StartAsync(guard.Token);
                await host.StopAsync(guard.Token);
                application.Context.State.ShouldBe(HostState.Stopped);
                await TestHealthEndpoint.AssertLivenessAsync(client, "Healthy", guard.Token);
                await host.DisposeAsync();
            }

            // Assert
            await TestHealthEndpoint.AssertLivenessAsync(client, "Unhealthy", guard.Token);
            return;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Health: a listener that failed under a running host ends readiness, not liveness, and shows only the failure's type (#2316)")]
    public async Task Readiness_WithFailedListener_ShouldBeUnhealthyAndNameTheServer()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = new RecordingEngine("orders");
        var servers = new List<RecordingServer>();
        foreach (string name in new[] { "first", "second" })
        {
            engine.AddServer(owner =>
            {
                var server = new RecordingServer([], name, owner);
                servers.Add(server);
                return server;
            });
        }

        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine);
        await using var application = builder.Build(guard.Token);
        IHost host = application;
        await host.StartAsync(guard.Token);
        var failure = new IOException("Cannot accept on /private/orders.sock", new SocketException((int)SocketError.NetworkDown));

        for (int attempt = 1; ; attempt++)
        {
            Uri endpoint = TestHealthEndpoint.Create();
            await using var listener = new DatabaseAdminEndpointService(endpoint, application.Context);
            if (!await TestHealthEndpoint.TryBindAsync(listener.StartAsync(guard.Token), endpoint, attempt)) { continue; }
            using var client = new HttpClient { BaseAddress = endpoint };
            await TestHealthEndpoint.ReadEntriesAsync(client, "/readyz", "Healthy", guard.Token);

            // Act
            servers[1].EndListener(failure);

            // Assert
            const string description = "Listeners that failed: server 1 of engine 'orders' (IOException (SocketException)). "
                + "Each accepts no further connection until the application is restarted.";
            foreach (string path in new[] { "/healthz", "/readyz" })
            {
                var entries = await TestHealthEndpoint.ReadEntriesAsync(client, path, "Unhealthy", guard.Token);
                entries.GetRawText().ShouldNotContain("/private/", Case.Sensitive);
                entries.GetProperty("database").GetProperty("status").GetString().ShouldBe("Healthy");
                var accepting = entries.GetProperty("database.accepting");
                accepting.GetProperty("status").GetString().ShouldBe("Unhealthy");
                accepting.GetProperty("description").GetString().ShouldBe(description);
                accepting.GetProperty("data").EnumerateObject().Select(item => (item.Name, item.Value.GetString()))
                    .ShouldBe([("server.1.engine", "orders"), ("server.1.fault", "IOException (SocketException)")]);
            }

            await TestHealthEndpoint.AssertLivenessAsync(client, "Healthy", guard.Token);
            var observation = await application.Context.GetHealthAsync("database.accepting", guard.Token);
            observation.Status.ShouldBe(DatabaseHealthStatus.Unhealthy);
            observation.Description.ShouldBe(description);
            observation.Data["server.1.fault"].ShouldBe("IOException (SocketException)");

            // The stop reports the failure after it stopped both servers.
            var thrown = await Record.ExceptionAsync(() => host.StopAsync(guard.Token));
            (thrown is AggregateException aggregate ? aggregate.InnerExceptions.ShouldHaveSingleItem() : thrown).ShouldBeSameAs(failure);
            servers.Select(server => server.Stops).ShouldBe([1, 1]);
            return;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Health: explicit endpoint answers probes with and without a control plane")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddHealthEndpoint_ConfiguredApplication_ShouldServeAndReleaseListener(bool managed)
    {
        // Arrange: keep the assigned port occupied so an implicit bind would fail.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var assigned = new TcpListener(IPAddress.Loopback, 0);
        assigned.Start();
        var variables = new Dictionary<string, string>
        {
            [AppEnvironment.Variables.Platform] = "test",
            [AppEnvironment.Variables.Endpoint("http", "HOST")] = "127.0.0.1",
            [AppEnvironment.Variables.Endpoint("http", "PORT")] = ((IPEndPoint)assigned.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [AppEnvironment.Variables.Endpoint("http", "SCHEME")] = "http",
        };
        if (managed)
        {
            variables[AppEnvironment.Variables.ControlPlaneEndpoint] = "https://control.test:443";
            variables[AppEnvironment.Variables.Resource] = "test/Cohesion.Database/databases/sample";
        }
        using var environment = AppEnvironment.Enter(AppEnvironmentScope.Create(variables, guard.Token));

        for (int attempt = 1; ; attempt++)
        {
            Uri endpoint = TestHealthEndpoint.Create();
            DatabaseApplicationBuilder builder = DatabaseApplication.CreateBuilder();
            builder.AddHealthEndpoint(new Uri($"http://127.0.0.1:{((IPEndPoint)assigned.LocalEndpoint).Port}"))
                .ShouldBeSameAs(builder);
            builder.AddHealthEndpoint(endpoint);
            await using DatabaseApplication application = builder.Build();
            application.Context.HostedServices.OfType<DatabaseAdminEndpointService>().ShouldHaveSingleItem();
            using var client = new HttpClient { BaseAddress = endpoint };

            // Act
            Task start = ((IHost)application).StartAsync(guard.Token);
            if (!await TestHealthEndpoint.TryBindAsync(start, endpoint, attempt)) { continue; }

            // Assert: Start awaited the bind, so no retry or delay is needed.
            foreach (string path in new[] { "/healthz", "/readyz", "/livez" })
            {
                using HttpResponseMessage response = await client.GetAsync(path, guard.Token);
                response.StatusCode.ShouldBe(HttpStatusCode.OK);
                var report = JsonElement.Parse(await response.Content.ReadAsStringAsync(guard.Token));
                report.GetProperty("status").GetString().ShouldBe("Healthy");
                var tags = report.GetProperty("entries").EnumerateObject().ToDictionary(
                    entry => entry.Name,
                    entry => entry.Value.GetProperty("tags").EnumerateArray().ShouldHaveSingleItem().GetString());
                if (path != "/livez")
                {
                    tags["database"].ShouldBe("ready");
                    tags["database.accepting"].ShouldBe("ready");
                }
                if (path != "/readyz") { tags["database.process"].ShouldBe("live"); }
                tags.Count.ShouldBe(path switch { "/healthz" => 3, "/readyz" => 2, _ => 1 });
            }
            await ((IHost)application).StopAsync(guard.Token);
            // A fresh connection observes listener shutdown without depending on the OS's
            // reuse policy for accepted connections that are still in TIME_WAIT.
            using var peer = new TcpClient();
            SocketException refusal = await Should.ThrowAsync<SocketException>(async () =>
                await peer.ConnectAsync(IPAddress.Loopback, endpoint.Port, guard.Token));
            refusal.SocketErrorCode.ShouldBe(SocketError.ConnectionRefused);
            return;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Health: a managed HTTP assignment alone creates no listener")]
    public async Task Build_WithManagedAssignmentOnly_ShouldCreateNoHealthListener()
    {
        // Arrange
        using var environment = AppEnvironment.Enter(AppEnvironmentScope.Create(new Dictionary<string, string>
        {
            [AppEnvironment.Variables.Platform] = "test",
            [AppEnvironment.Variables.ControlPlaneEndpoint] = "https://control.test:443",
            [AppEnvironment.Variables.Resource] = "test/Cohesion.Database/databases/sample",
            [AppEnvironment.Variables.Endpoint("http", "HOST")] = "127.0.0.1",
            [AppEnvironment.Variables.Endpoint("http", "PORT")] = "5740",
            [AppEnvironment.Variables.Endpoint("http", "SCHEME")] = "http",
        }, CancellationToken.None));

        // Act
        await using DatabaseApplication application = DatabaseApplication.CreateBuilder().Build();

        // Assert
        application.Context.HostedServices.OfType<DatabaseAdminEndpointService>().ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Health: unsupported platform assignments keep explicit health or omit the listener (#1790)")]
    [InlineData("https", "127.0.0.1", false)]
    [InlineData("https", "127.0.0.1", true)]
    [InlineData("tcp", "127.0.0.1", false)]
    [InlineData("tcp", "127.0.0.1", true)]
    [InlineData("http", "example.test", false)]
    [InlineData("http", "example.test", true)]
    public async Task Build_UnsupportedPlatformHealthEndpoint_ShouldKeepApplicationAvailable(string scheme, string host, bool explicitHealth)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var environment = AppEnvironment.Enter(AppEnvironmentScope.Create(new Dictionary<string, string>
        {
            [AppEnvironment.Variables.Platform] = "test",
            [AppEnvironment.Variables.ControlPlaneEndpoint] = "https://control.test:443",
            [AppEnvironment.Variables.Resource] = "test/Cohesion.Database/databases/sample",
            [AppEnvironment.Variables.Endpoint("http", "HOST")] = host,
            [AppEnvironment.Variables.Endpoint("http", "PORT")] = "5740",
            [AppEnvironment.Variables.Endpoint("http", "SCHEME")] = scheme,
        }, guard.Token));

        for (int attempt = 1; ; attempt++)
        {
            Uri? endpoint = explicitHealth ? TestHealthEndpoint.Create() : null;
            int constructions = 0;
            DatabaseApplicationBuilder builder = DatabaseApplication.CreateBuilder();
            builder.AddEngine("recording-engine", _ => { constructions++; return new RecordingEngine(); });
            if (endpoint is not null) { builder.AddHealthEndpoint(endpoint); }

            // Act
            await using DatabaseApplication application = builder.Build();
            Task start = ((IHost)application).StartAsync(guard.Token);
            if (!await TestHealthEndpoint.TryBindAsync(start, endpoint, attempt)) { continue; }

            // Assert
            constructions.ShouldBe(1);
            application.Context.State.ShouldBe(HostState.Started);
            application.Context.HostedServices.OfType<DatabaseAdminEndpointService>().Count().ShouldBe(explicitHealth ? 1 : 0);
            if (explicitHealth)
            {
                using var client = new HttpClient { BaseAddress = endpoint };
                using HttpResponseMessage response = await client.GetAsync("/readyz", guard.Token);
                response.StatusCode.ShouldBe(HttpStatusCode.OK);
            }
            await ((IHost)application).StopAsync(guard.Token);
            Should.Throw<InvalidOperationException>(() => builder.Services.AddSingleton(new object()));
            return;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Health: unsupported listener configuration is refused at registration (#1790)")]
    [InlineData("https://127.0.0.1:5740")]
    [InlineData("tcp://127.0.0.1:5740")]
    [InlineData("http://example.test:5740")]
    public async Task AddHealthEndpoint_UnsupportedEndpoint_ShouldRefuse(string endpoint)
    {
        // Arrange
        DatabaseApplicationBuilder builder = DatabaseApplication.CreateBuilder();

        // Act / Assert
        Should.Throw<InvalidOperationException>(() => builder.AddHealthEndpoint(new Uri(endpoint)));
        Should.Throw<ArgumentNullException>(() => builder.AddHealthEndpoint(null!));
        await using DatabaseApplication application = builder.Build();
        Should.Throw<InvalidOperationException>(() => builder.AddHealthEndpoint(new Uri("http://127.0.0.1:5740")));
    }
}
