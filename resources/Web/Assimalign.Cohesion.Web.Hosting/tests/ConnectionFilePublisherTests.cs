using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.Security;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Hosting.Internal;
using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.Http.Connections;
using Assimalign.Cohesion.JsonSchema;
using Assimalign.Cohesion.Web.Api;
using Assimalign.Cohesion.Web.Hosting.Internal;
using Assimalign.Cohesion.Web.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Web.OpenApi;
using Assimalign.Cohesion.Web.Routing;
using Assimalign.Cohesion.Web.Server;

namespace Assimalign.Cohesion.Web.Hosting.Tests;

/// <summary>
/// Exercises the Local entry point with real ephemeral listeners and the built router.
/// </summary>
[Collection(nameof(TelemetryCollection))]
public sealed class ConnectionFilePublisherTests
{
    /// <summary>
    /// The file is visible between the last server's start and the first server's stop.
    /// </summary>
    /// <returns>The lifecycle check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Start: Local publishes bound URLs, routes and OpenAPI documents until stop")]
    public async Task StartAsync_LocalEntryPoint_ShouldPublishTheBuiltApplicationAsync()
    {
        // Arrange
        using var program = new LocalWebProgram();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var certificate = SelfSignedCertificateFactory.Create("localhost");
        var builder = program.CreateBuilder();
        var tcp = TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Any, 0));
        builder.Server.UseServer(options =>
        {
            options.UseHttp1(() => tcp);
            options.UseHttps(tls => tls.EndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                new TlsServerOptions { AuthenticationOptions = { ServerCertificate = certificate } });
        });
        var observer = new ObservingServer(program.RunDirectory);
        ((IWebApplicationBuilder)builder).AddServer(observer);
        builder.Services.AddRouting();
        builder.Services.AddOpenApi();
        await using WebApplication app = builder.Build();
        var routes = app.UseRouting();
        var handler = new RouterRouteHandler(_ => Task.CompletedTask);
        routes.Map([HttpMethod.Get, new HttpMethod("patch")], "/orders/{id:int}", handler).WithName("order");
        app.MapOpenApi();
        routes.Map(Array.Empty<HttpMethod>(), "status", handler).ExcludeFromDescription();
        app.MapOpenApi("/custom/Orders.YML");
        Directory.Exists(program.RunDirectory).ShouldBeFalse();

        // Act
        await ((IHost)app).StartAsync(timeout.Token);

        // Assert
        observer.VisibleOnStart.ShouldBe(false);
        string path = Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem();
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.GetUnixFileMode(program.RunDirectory).ShouldBe(fileMode | UnixFileMode.UserExecute);
            File.GetUnixFileMode(path).ShouldBe(fileMode);
        }
        ConnectionFile.TryRead(path, out var parsed, requirePrivateWrite: true).ShouldBeTrue();
        var file = parsed.ShouldNotBeNull();
        file.ProcessId.ShouldBe(Environment.ProcessId);
        file.Application.ShouldBe(Assembly.GetEntryAssembly()?.GetName().Name ?? "web");
        file.Environment.ShouldBe("Local");
        file.CohesionVersion.ShouldBe(typeof(WebApplication).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0]);
        var web = file.Resources.ShouldHaveSingleItem().ShouldBeOfType<WebResource>();
        int port = tcp.EndPoint.ShouldBeOfType<IPEndPoint>().Port;
        port.ShouldBeGreaterThan(0);
        var endpoints = app.Context.Servers.OfType<WebApplicationServer>().Single().EndPoints;
        endpoints[0].Scheme.ShouldBe(HttpScheme.Http);
        endpoints[1].Scheme.ShouldBe(HttpScheme.Https);
        int securePort = endpoints[1].EndPoint.ShouldBeOfType<IPEndPoint>().Port;
        securePort.ShouldBeGreaterThan(0);
        web.Endpoints.ShouldBe([$"http://127.0.0.1:{port}", $"https://127.0.0.1:{securePort}"]);
        web.Routes.Length.ShouldBe(2);
        web.Routes[0].Methods.ShouldBe(["GET", "PATCH"]);
        web.Routes[0].Pattern.ShouldBe("/orders/{id:int}");
        web.Routes[0].Name.ShouldBe("order");
        web.Routes[1].Methods.ShouldBeEmpty();
        web.Routes[1].Pattern.ShouldBe("status");
        web.Routes[1].Name.ShouldBeNull();
        web.OpenApi.ShouldBe([new OpenApiRoute("/openapi/v1.json", "json"), new OpenApiRoute("/custom/Orders.YML", "yaml")]);
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        var resource = json.RootElement.GetProperty("resources")[0];
        resource.GetProperty("kind").GetString().ShouldBe("web");
        resource.TryGetProperty("routesTruncated", out _).ShouldBeFalse();
        resource.GetProperty("routes")[1].TryGetProperty("name", out _).ShouldBeFalse();
        var schema = JsonSchemaDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "cohesion.run.json")));
        schema.IsValid(json.RootElement, new JsonSchemaEvaluationOptions { FormatAssertion = true }).ShouldBeTrue();

        await ((IHost)app).StopAsync(timeout.Token);
        observer.VisibleOnStop.ShouldBe(false);
        Directory.GetFiles(program.RunDirectory).ShouldBeEmpty();
    }

    /// <summary>
    /// Publication is independent of the other Local console defaults and decided at build time.
    /// </summary>
    /// <param name="environment">The environment of this program.</param>
    /// <param name="setting">The configuration value at build time.</param>
    /// <param name="expected">Whether a run file is expected.</param>
    /// <returns>The configuration check.</returns>
    [Theory(DisplayName = "Cohesion Test [Web.Hosting] - Build: only Local publishes and only Boolean false opts out")]
    [InlineData("Production", "true", false)]
    [InlineData("Development", "true", false)]
    [InlineData("Local", "FaLsE", false)]
    [InlineData("local", "other", true)]
    public async Task Build_EnvironmentAndSetting_ShouldDecideOnceAsync(string environment, string setting, bool expected)
    {
        // Arrange
        using var program = new LocalWebProgram(environment);
        var builder = program.CreateBuilder($"--Cohesion:ConnectionFile={setting}");
        await using IHost app = builder.Build();
        builder.Configuration["Cohesion:ConnectionFile"] = (!expected).ToString();

        // Act
        await app.StartAsync(CancellationToken.None);

        // Assert
        Directory.Exists(program.RunDirectory).ShouldBe(expected);
        if (expected) { Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem(); }
    }

    /// <summary>
    /// A nested host cannot publish, even with a real Local listener.
    /// </summary>
    /// <returns>The nested host check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Start: parameterless CreateBuilder never publishes")]
    public async Task StartAsync_NestedLocalHost_ShouldLeaveNoDirectoryAsync()
    {
        // Arrange
        using var program = new LocalWebProgram();
        var builder = WebApplication.CreateBuilder();
        builder.ConnectionFileDirectory = program.RunDirectory;
        builder.Server.UseServer(options => options.UseHttp1(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0)));
        await using IHost app = builder.Build();

        // Act
        await app.StartAsync(CancellationToken.None);

        // Assert
        builder.Environment.IsLocal().ShouldBeTrue();
        Directory.Exists(program.RunDirectory).ShouldBeFalse();
    }

    /// <summary>
    /// A custom server alone supplies no discoverable HTTP listener.
    /// </summary>
    /// <returns>The custom server check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Start: an application with only a custom server skips publication")]
    public async Task StartAsync_CustomServerOnly_ShouldLeaveNoDirectoryAsync()
    {
        // Arrange
        using var program = new LocalWebProgram();
        var builder = program.CreateBuilder();
        ((IWebApplicationBuilder)builder).AddServer(new ObservingServer(program.RunDirectory));
        await using IHost app = builder.Build();

        // Act
        await app.StartAsync(CancellationToken.None);

        // Assert
        Directory.Exists(program.RunDirectory).ShouldBeFalse();
    }

    /// <summary>
    /// A replacement pipeline does not use the application's feature set.
    /// </summary>
    /// <returns>The replacement pipeline check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Start: a replacement pipeline publishes only its listeners")]
    public async Task StartAsync_ReplacedPipeline_ShouldLeaveApplicationFeaturesUnresolvedAsync()
    {
        // Arrange
        using var program = new LocalWebProgram();
        var builder = program.CreateBuilder();
        ((IWebApplicationBuilder)builder).AddPipeline(new WebApplicationPipeline(_ => Task.CompletedTask));
        ((IWebApplicationBuilder)builder).AddFeature(_ => throw new InvalidOperationException());
        await using IHost app = builder.Build();

        // Act
        await app.StartAsync(CancellationToken.None);

        // Assert
        ConnectionFile.TryRead(Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem(), out var file).ShouldBeTrue();
        var web = file.ShouldNotBeNull().Resources.ShouldHaveSingleItem().ShouldBeOfType<WebResource>();
        web.Endpoints.ShouldHaveSingleItem();
        web.Routes.ShouldBeEmpty();
    }

    /// <summary>
    /// Two Local Web programs leave the live Database file in the same process alone.
    /// </summary>
    /// <returns>The naming, sweep and disposal check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Dispose: Web and Database programs in one process have independent run files")]
    public async Task DisposeAsync_SharedProcess_ShouldRemoveOnlyItsOwnFileAsync()
    {
        // Arrange
        using var program = new LocalWebProgram();
        using var process = Process.GetCurrentProcess();
        string application = Assembly.GetEntryAssembly()?.GetName().Name ?? "web";
        var database = new ConnectionFile(process.Id, process.StartTime.ToUniversalTime(), application,
            [new DatabaseResource("orders", "Sql", ["cohesion-db://127.0.0.1:5740"], ["store"])]);
        Directory.CreateDirectory(program.RunDirectory);
        string original = Path.Combine(program.RunDirectory, database.FileName);
        File.WriteAllBytes(original, database.Serialize());
        await using IHost first = program.CreateBuilder().Build();
        await first.StartAsync(CancellationToken.None);
        string firstPath = Directory.GetFiles(program.RunDirectory).Single(path => path != original);

        // Act
        await using (IHost second = program.CreateBuilder().Build())
        {
            await second.StartAsync(CancellationToken.None);
            var paths = Directory.GetFiles(program.RunDirectory);
            paths.Length.ShouldBe(3);
            string secondPath = paths.Single(path => path != original && path != firstPath);
            string stem = Path.GetFileNameWithoutExtension(original);
            Path.GetFileName(firstPath).ShouldStartWith(stem + ".web.", Case.Sensitive);
            Path.GetFileName(secondPath).ShouldStartWith(stem + ".web.", Case.Sensitive);
            ConnectionFile.TryGetProcessId(Path.GetFileName(secondPath), out int id).ShouldBeTrue();
            id.ShouldBe(process.Id);
            await first.StopAsync(CancellationToken.None);
            File.Exists(firstPath).ShouldBeFalse();
            File.Exists(secondPath).ShouldBeTrue();
        }

        // Assert
        Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem().ShouldBe(original);
        File.ReadAllBytes(original).ShouldBe(database.Serialize());
    }

    /// <summary>
    /// Formatting does not depend on the availability of an IPv6 socket.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - FormatEndpoint: IPv6 HTTPS wildcards use bracketed loopback")]
    public void FormatEndpoint_Ipv6Wildcard_ShouldKeepPortAndScheme()
    {
        // Arrange
        var endpoint = new IPEndPoint(IPAddress.IPv6Any, 5001);

        // Act
        string url = ConnectionFile.FormatEndpoint("https", endpoint);

        // Assert
        url.ShouldBe("https://[::1]:5001");
    }

    /// <summary>
    /// An IPv6 wildcard URL has a bracketed loopback host and an assigned port.
    /// </summary>
    /// <returns>The IPv6 check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Start: IPv6 wildcard listeners advertise bracketed loopback")]
    public async Task StartAsync_Ipv6Wildcard_ShouldPublishLoopbackAsync()
    {
        // Arrange
        if (!Socket.OSSupportsIPv6) { return; }
        using var program = new LocalWebProgram();
        var builder = program.CreateBuilder();
        builder.Server.UseServer(options => options.UseHttp1(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.IPv6Any, 0)));
        await using WebApplication app = builder.Build();

        // Act
        await ((IHost)app).StartAsync(CancellationToken.None);

        // Assert
        var endpoint = app.Context.Servers.Single().ShouldBeOfType<WebApplicationServer>()
            .EndPoints.ShouldHaveSingleItem().EndPoint.ShouldBeOfType<IPEndPoint>();
        endpoint.Port.ShouldBeGreaterThan(0);
        ConnectionFile.TryRead(Directory.GetFiles(program.RunDirectory).Single(), out var file).ShouldBeTrue();
        var web = file.ShouldNotBeNull().Resources.Single().ShouldBeOfType<WebResource>();
        web.Endpoints.ShouldBe([$"http://[::1]:{endpoint.Port}"]);
        web.Routes.ShouldBeEmpty();
        web.OpenApi.ShouldBeEmpty();
    }

    /// <summary>
    /// A reader and the schema both reject an untruncated over-limit table.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - TryParse: reject more than 4096 routes even within the file size limit")]
    public void TryParse_TooManyRoutes_ShouldFailValidation()
    {
        // Arrange
        var routes = Enumerable.Repeat(new WebRoute([], "/"), 4097).ToArray();
        var web = new WebResource(["http://127.0.0.1:5000"], routes, []);
        byte[] data = new ConnectionFile(42, DateTime.UtcNow, "Shop", [web]).Serialize();
        var schema = JsonSchemaDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "cohesion.run.json")));

        // Act
        bool accepted = ConnectionFile.TryParse(data, out _);
        bool valid = schema.IsValid(JsonElement.Parse(data), new JsonSchemaEvaluationOptions { FormatAssertion = true });

        // Assert
        data.Length.ShouldBeLessThan(1024 * 1024);
        accepted.ShouldBeFalse();
        valid.ShouldBeFalse();
    }

    /// <summary>
    /// Document routes do not consume ordinary route slots, even after the cutoff.
    /// </summary>
    /// <param name="count">The number of ordinary routes.</param>
    /// <param name="truncated">Whether the snapshot should report omitted routes.</param>
    /// <returns>The large route table check.</returns>
    [Theory(DisplayName = "Cohesion Test [Web.Hosting] - Start: preserve the first 4096 routes and every document")]
    [InlineData(4096, false)]
    [InlineData(4097, true)]
    public async Task StartAsync_LargeRouteTable_ShouldRespectLimitAsync(int count, bool truncated)
    {
        // Arrange
        using var program = new LocalWebProgram();
        var builder = program.CreateBuilder();
        builder.Services.AddRouting();
        builder.Services.AddOpenApi();
        await using WebApplication app = builder.Build();
        var routes = app.UseRouting();
        app.MapOpenApi();
        for (int index = 0; index < count; index++)
        {
            routes.Map(new Route(HttpMethod.Get, $"/items/{index}"));
        }
        app.MapOpenApi("/late.yaml");

        // Act
        await ((IHost)app).StartAsync(CancellationToken.None);

        // Assert
        string path = Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem();
        new FileInfo(path).Length.ShouldBeGreaterThan(64L * 1024);
        ConnectionFile.TryRead(path, out var file).ShouldBeTrue();
        var web = file.ShouldNotBeNull().Resources.Single().ShouldBeOfType<WebResource>();
        web.Routes.Select(route => route.Pattern).ShouldBe(Enumerable.Range(0, 4096).Select(index => $"/items/{index}"));
        web.RoutesTruncated.ShouldBe(truncated);
        web.OpenApi.ShouldBe([new OpenApiRoute("/openapi/v1.json", "json"), new OpenApiRoute("/late.yaml", "yaml")]);
    }
}
