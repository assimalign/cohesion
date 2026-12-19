using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Quic;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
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
using Assimalign.Cohesion.Http.Connections;
using Assimalign.Cohesion.JsonSchema;
using Assimalign.Cohesion.Web.Api;
using Assimalign.Cohesion.Web.Hosting.Internal;
using Assimalign.Cohesion.Web.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Web.OpenApi;
using Assimalign.Cohesion.Web.Routing;
using Assimalign.Cohesion.Web.Server;
using HttpMethod = Assimalign.Cohesion.Http.HttpMethod;

namespace Assimalign.Cohesion.Web.Hosting.Tests;

/// <summary>
/// Exercises the Local entry point with real ephemeral listeners and the built router.
/// </summary>
[Collection(nameof(TelemetryCollection))]
public sealed class WebDevelopmentFilePublisherTests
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
        builder.Server.UseServer(options =>
        {
            options.UseHttp1(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Any, 0));
            // A raw factory between hosted listeners must not displace either URL.
            options.UseHttp1(() => TcpConnectionListener.Create(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0)));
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
        string folder = Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem();
        string manifestPath = Path.Combine(folder, DevelopmentManifest.FileName);
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.GetUnixFileMode(program.RunDirectory).ShouldBe(fileMode | UnixFileMode.UserExecute);
            File.GetUnixFileMode(folder).ShouldBe(fileMode | UnixFileMode.UserExecute);
            File.GetUnixFileMode(manifestPath).ShouldBe(fileMode);
            File.GetUnixFileMode(Path.Combine(folder, WebDevelopmentFile.FileName)).ShouldBe(fileMode);
        }
        DevelopmentDirectory.TryReadFile(folder, WebDevelopmentFile.FileName, out var parsed, out var bytes).ShouldBeTrue();
        var file = parsed.ShouldNotBeNull();
        file.Host.ShouldBe("web");
        file.Files.ShouldBe(["web.json"]);
        file.ProcessId.ShouldBe(Environment.ProcessId);
        file.Application.ShouldBe(Assembly.GetEntryAssembly()?.GetName().Name ?? "web");
        file.Environment.ShouldBe("Local");
        file.CohesionVersion.ShouldBe(typeof(WebApplication).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0]);
        WebDevelopmentFile.TryParse(bytes, out var snapshot).ShouldBeTrue();
        var web = snapshot.ShouldNotBeNull();
        web.Endpoints.Length.ShouldBe(2);
        AssertBoundUrl(web.Endpoints[0], "http://127.0.0.1");
        AssertBoundUrl(web.Endpoints[1], "https://127.0.0.1");
        using var client = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, remote, _, _) => certificate.Equals(remote),
        });
        foreach (string url in web.Endpoints)
        {
            using var response = await client.GetAsync($"{url}/status", timeout.Token);
            response.IsSuccessStatusCode.ShouldBeTrue();
        }
        web.Routes.Length.ShouldBe(2);
        web.Routes[0].Methods.ShouldBe(["GET", "PATCH"]);
        web.Routes[0].Pattern.ShouldBe("/orders/{id:int}");
        web.Routes[0].Name.ShouldBe("order");
        web.Routes[1].Methods.ShouldBeEmpty();
        web.Routes[1].Pattern.ShouldBe("status");
        web.Routes[1].Name.ShouldBeNull();
        web.OpenApi.ShouldBe([new OpenApiRoute("/openapi/v1.json", "json"), new OpenApiRoute("/custom/Orders.YML", "yaml")]);
        using var json = JsonDocument.Parse(bytes);
        var resource = json.RootElement;
        resource.GetProperty("schema").GetInt32().ShouldBe(1);
        resource.TryGetProperty("routesTruncated", out _).ShouldBeFalse();
        resource.GetProperty("routes")[1].TryGetProperty("name", out _).ShouldBeFalse();
        var options = new JsonSchemaEvaluationOptions { FormatAssertion = true };
        var schema = JsonSchemaDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "development.web.schema.json")));
        schema.IsValid(resource, options).ShouldBeTrue();
        foreach (JsonElement example in schema.Source.GetProperty("examples").EnumerateArray())
        {
            schema.IsValid(example, options).ShouldBeTrue();
            WebDevelopmentFile.TryParse(Encoding.UTF8.GetBytes(example.GetRawText()), out _).ShouldBeTrue();
        }
        var manifestSchema = JsonSchemaDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "development.manifest.schema.json")));
        manifestSchema.IsValid(JsonElement.Parse(File.ReadAllBytes(manifestPath)), options).ShouldBeTrue();

        await ((IHost)app).StopAsync(timeout.Token);
        observer.VisibleOnStop.ShouldBe(false);
        Directory.GetFileSystemEntries(program.RunDirectory).ShouldBeEmpty();
    }

    /// <summary>
    /// Publication is independent of the other Local console defaults and decided at build time.
    /// </summary>
    /// <param name="environment">The environment of this program.</param>
    /// <param name="setting">The configuration value at build time.</param>
    /// <param name="expected">Whether development files are expected.</param>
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
        var builder = program.CreateBuilder($"--Cohesion:DevelopmentFiles={setting}");
        await using IHost app = builder.Build();
        builder.Configuration["Cohesion:DevelopmentFiles"] = (!expected).ToString();

        // Act
        await app.StartAsync(CancellationToken.None);

        // Assert
        Directory.Exists(program.RunDirectory).ShouldBe(expected);
        if (expected) { Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem(); }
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
        builder.DevelopmentFilesDirectory = program.RunDirectory;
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
        var options = new HttpConnectionListenerOptions();
        options.UseHttp1(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        builder.Server.UseServer<WebApplicationServer>(services => new WebApplicationServer(new WebApplicationServerOptions
        {
            Pipeline = services.GetRequiredService<IWebApplicationPipeline>(),
            Listener = options,
        }));
        await using IHost app = builder.Build();

        // Act
        await app.StartAsync(CancellationToken.None);

        // Assert
        Directory.Exists(program.RunDirectory).ShouldBeFalse();
    }

    /// <summary>
    /// Raw transports bind as usual but supply no URLs for web.json.
    /// </summary>
    /// <returns>The raw transport check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Start: raw listener instances and factories are skipped")]
    public async Task StartAsync_RawTransports_ShouldSkipBothRegistrationsAsync()
    {
        // Arrange
        using var program = new LocalWebProgram();
        var builder = program.CreateBuilder();
        var instance = TcpConnectionListener.Create(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        var fromFactory = TcpConnectionListener.Create(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        builder.Server.UseServer(options => options.UseHttp1(instance).UseHttp1(() => fromFactory));
        await using IHost app = builder.Build();

        // Act
        await app.StartAsync(CancellationToken.None);

        // Assert
        instance.EndPoint.ShouldBeOfType<IPEndPoint>().Port.ShouldBeGreaterThan(0);
        fromFactory.EndPoint.ShouldBeOfType<IPEndPoint>().Port.ShouldBeGreaterThan(0);
        Directory.Exists(program.RunDirectory).ShouldBeFalse();
    }

    /// <summary>
    /// Each server contributes its own listeners in the order the host starts the servers.
    /// </summary>
    /// <param name="protocol">The configured cleartext protocol on the second server.</param>
    /// <returns>The server order check.</returns>
    [Theory(DisplayName = "Cohesion Test [Web.Hosting] - Start: two composed servers publish URLs in server order")]
    [InlineData("Http1")]
    [InlineData("Http2")]
    public async Task StartAsync_TwoComposedServers_ShouldPublishInServerOrderAsync(string protocol)
    {
        // Arrange
        using var program = new LocalWebProgram();
        using var certificate = SelfSignedCertificateFactory.Create("localhost");
        var builder = program.CreateBuilder($"--Http:Endpoints:Main:Protocol={protocol}",
            "--Http:Endpoints:Main:Host=127.0.0.1", "--Http:Endpoints:Main:Port=0");
        builder.Server.UseServer(options => options.UseHttp1s(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            new TlsServerOptions { AuthenticationOptions = { ServerCertificate = certificate } }));
        new WebApplicationServerBuilder(builder).UseConfiguration(builder.Configuration);
        await using WebApplication app = builder.Build();

        // Act
        await ((IHost)app).StartAsync(CancellationToken.None);

        // Assert
        app.Context.Servers.Count().ShouldBe(2);
        var web = ReadWebFile(program);
        web.Endpoints.Length.ShouldBe(2);
        AssertBoundUrl(web.Endpoints[0], "https://127.0.0.1");
        AssertBoundUrl(web.Endpoints[1], "http://127.0.0.1");
    }

    /// <summary>
    /// Materializing the factories needs no native QUIC support or open sockets.
    /// </summary>
    /// <returns>The registration order check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Listener factories: IP streams precede HTTP/3 in registration order")]
    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public async Task AddBoundUrls_InterleavedRegistrations_ShouldGroupIpListenersAsync()
    {
        // Arrange
        var options = new HttpConnectionListenerOptions();
        options.UseHttp3(quic => quic.EndPoint = new IPEndPoint(IPAddress.IPv6Any, 8443));
        options.UseHttp2s(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 443), new TlsServerOptions());
        options.UseHttp1(tcp => tcp.EndPoint = new DnsEndPoint("localhost", 8000));
        options.UseHttp3(quic => quic.EndPoint = new IPEndPoint(IPAddress.Loopback, 4433), new TlsServerOptions());
        options.UseHttp2(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 8080));
        var urls = new List<string>();

        // Act
        var listeners = WebDevelopmentListeners.Begin(options);
        try
        {
            await using var listener = new HttpConnectionListener(options);
            listeners.AddBoundUrls(urls);
        }
        finally
        {
            WebDevelopmentListeners.End(options);
        }

        // Assert
        urls.ShouldBe(["https://127.0.0.1:443", "http://127.0.0.1:8080",
            "https://[::1]:8443", "https://127.0.0.1:4433"]);
    }

    /// <summary>
    /// A QUIC registration made first still follows all TCP listeners in the published snapshot.
    /// </summary>
    /// <returns>The bound QUIC endpoint check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Start: HTTP/3 publishes its assigned HTTPS port after stream listeners")]
    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public async Task StartAsync_Http3BeforeHttp1_ShouldPublishHttpsLastAsync()
    {
        if (!QuicListener.IsSupported) { return; }

        // Arrange
        using var program = new LocalWebProgram();
        using var certificate = SelfSignedCertificateFactory.Create("localhost");
        var builder = program.CreateBuilder();
        builder.Server.UseServer(options =>
        {
            options.UseHttp3(quic =>
            {
                quic.EndPoint = new IPEndPoint(IPAddress.Loopback, 0);
                quic.ServerAuthenticationOptions.ServerCertificate = certificate;
            });
            options.UseHttp1(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        });
        await using IHost app = builder.Build();

        // Act
        await app.StartAsync(CancellationToken.None);

        // Assert
        var web = ReadWebFile(program);
        web.Endpoints.Length.ShouldBe(2);
        AssertBoundUrl(web.Endpoints[0], "http://127.0.0.1");
        AssertBoundUrl(web.Endpoints[1], "https://127.0.0.1");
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
        var web = ReadWebFile(program);
        AssertBoundUrl(web.Endpoints.ShouldHaveSingleItem(), "http://127.0.0.1");
        web.Routes.ShouldBeEmpty();
    }

    /// <summary>
    /// Two Local Web programs leave the live Database file in the same process alone.
    /// </summary>
    /// <returns>The naming, sweep and disposal check.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Dispose: Web and Database programs in one process have independent folders")]
    public async Task DisposeAsync_SharedProcess_ShouldRemoveOnlyItsOwnFileAsync()
    {
        // Arrange
        using var program = new LocalWebProgram();
        using var process = Process.GetCurrentProcess();
        string application = Assembly.GetEntryAssembly()?.GetName().Name ?? "web";
        var database = new DevelopmentManifest(process.Id, process.StartTime.ToUniversalTime(), application,
            "database", ["database.json"]);
        string original = Directory.CreateDirectory(Path.Combine(program.RunDirectory,
            DevelopmentDirectory.GetFolderName(process.Id, application, "database", 0))).FullName;
        string manifest = Path.Combine(original, DevelopmentManifest.FileName);
        File.WriteAllText(Path.Combine(original, "database.json"), """{"schema":1,"engines":[]}""");
        File.WriteAllBytes(manifest, database.Serialize());
        await using IHost first = program.CreateBuilder().Build();
        await first.StartAsync(CancellationToken.None);
        string firstPath = Directory.GetDirectories(program.RunDirectory).Single(path => path != original);

        // Act
        await using (IHost second = program.CreateBuilder().Build())
        {
            await second.StartAsync(CancellationToken.None);
            var paths = Directory.GetDirectories(program.RunDirectory);
            paths.Length.ShouldBe(3);
            string secondPath = paths.Single(path => path != original && path != firstPath);
            string stem = DevelopmentDirectory.GetFolderName(process.Id, application, "web", 0);
            Path.GetFileName(firstPath).ShouldStartWith(stem, Case.Sensitive);
            Path.GetFileName(secondPath).ShouldStartWith(stem + ".", Case.Sensitive);
            DevelopmentDirectory.TryGetProcessId(Path.GetFileName(secondPath), out int id).ShouldBeTrue();
            id.ShouldBe(process.Id);
            await first.StopAsync(CancellationToken.None);
            Directory.Exists(firstPath).ShouldBeFalse();
            Directory.Exists(secondPath).ShouldBeTrue();
        }

        // Assert
        Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem().ShouldBe(original);
        File.ReadAllBytes(manifest).ShouldBe(database.Serialize());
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
        string url = DevelopmentFileFormat.FormatEndpoint("https", endpoint);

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
        var web = ReadWebFile(program);
        AssertBoundUrl(web.Endpoints.ShouldHaveSingleItem(), "http://[::1]");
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
        var web = new WebDevelopmentFile(["http://127.0.0.1:5000"], routes, []);
        byte[] data = web.Serialize();
        var schema = JsonSchemaDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "development.web.schema.json")));

        // Act
        bool accepted = WebDevelopmentFile.TryParse(data, out _);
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
        string folder = Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem();
        new FileInfo(Path.Combine(folder, WebDevelopmentFile.FileName)).Length.ShouldBeGreaterThan(64L * 1024);
        var web = ReadWebFile(program);
        web.Routes.Select(route => route.Pattern).ShouldBe(Enumerable.Range(0, 4096).Select(index => $"/items/{index}"));
        web.RoutesTruncated.ShouldBe(truncated);
        web.OpenApi.ShouldBe([new OpenApiRoute("/openapi/v1.json", "json"), new OpenApiRoute("/late.yaml", "yaml")]);
    }

    /// <summary>
    /// A Web snapshot must be independently readable.
    /// </summary>
    /// <param name="invalid">A malformed Web file.</param>
    [Theory(DisplayName = "Cohesion Test [Web.Hosting] - TryParse: reject an invalid Web snapshot")]
    [InlineData("""{"endpoints":[],"routes":[]}""")]
    [InlineData("""{"schema":2,"endpoints":[],"routes":[]}""")]
    [InlineData("""{"schema":1,"endpoints":[]}""")]
    [InlineData("""{"schema":1,"endpoints":["https://user@127.0.0.1:5001"],"routes":[]}""")]
    [InlineData("""{"schema":1,"endpoints":[],"routes":[{"pattern":"/","methods":["get"]}]}""")]
    [InlineData("""{"schema":1,"endpoints":[],"routes":[{"pattern":42,"methods":[]}]}""")]
    [InlineData("""{"schema":1,"endpoints":[],"routes":[{"pattern":"/","methods":[],"name":""}]}""")]
    [InlineData("""{"schema":1,"endpoints":[],"routes":[],"routesTruncated":"true"}""")]
    [InlineData("""{"schema":1,"endpoints":[],"routes":[],"openApi":[{"document":"/api","format":"xml"}]}""")]
    public void TryParse_InvalidWebFields_ShouldRejectFile(string invalid)
    {
        WebDevelopmentFile.TryParse(Encoding.UTF8.GetBytes(invalid), out _).ShouldBeFalse();
    }

    private static WebDevelopmentFile ReadWebFile(LocalWebProgram program)
    {
        string folder = Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem();
        DevelopmentDirectory.TryReadFile(folder, WebDevelopmentFile.FileName, out _, out var bytes).ShouldBeTrue();
        WebDevelopmentFile.TryParse(bytes, out var file).ShouldBeTrue();
        return file.ShouldNotBeNull();
    }

    private static void AssertBoundUrl(string url, string origin)
    {
        int port = new Uri(url).Port;
        port.ShouldBeGreaterThan(0);
        url.ShouldBe($"{origin}:{port}");
    }
}
