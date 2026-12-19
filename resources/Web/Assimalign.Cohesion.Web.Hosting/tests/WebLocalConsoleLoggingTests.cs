using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.FileSystem;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.Logging;
using Assimalign.Cohesion.Testing;
using Assimalign.Cohesion.Web.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Web.Routing;

namespace Assimalign.Cohesion.Web.Hosting.Tests;

[Collection(nameof(TelemetryCollection))]
public sealed class WebLocalConsoleLoggingTests : IDisposable
{
    private DirectoryInfo? _contentRoot;

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Local console: Should print the bound address and mapped routes at startup")]
    public async Task StartAsync_WithALocalEntryPoint_ShouldWriteAddressAndRoutesAsync()
    {
        // Arrange
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        using EventSourceRecorder serverEvents = new(await ServerDiagnosticsSource.GetAsync(), EventLevel.Informational);
        using StringWriter output = new();
        TextWriter previous = Console.Out;
        Console.SetOut(output);
        try
        {
            WebApplicationBuilder builder = CreateEntryPointBuilder(AppEnvironment.Keys.Local,
                "--Http:Endpoints:LocalConsole:Host=127.0.0.1",
                "--Http:Endpoints:LocalConsole:Port=0");
            builder.Services.AddRouting();
            await using WebApplication application = builder.Build();
            IRouterBuilder routes = application.UseRouting();
            routes.Map(new Route(HttpMethod.Get, "/local-console/books"));
            routes.Map(new Route(HttpMethod.Get, "/local-console/items/{id:int}"));

            // Act
            await ((IWebApplication)application).StartAsync(timeout.Token);

            // Assert
            builder.Environment.IsLocal().ShouldBeTrue();
            builder.Logging.HasProviders.ShouldBeTrue();
            EventWrittenEventArgs bound = serverEvents.Events
                .Where(entry => entry.EventName == "ServerBound").ShouldHaveSingleItem();
            IPEndPoint endPoint = IPEndPoint.Parse((string)bound.Payload![2]!);
            endPoint.Address.ShouldBe(IPAddress.Loopback);
            endPoint.Port.ShouldBeGreaterThan(0);
            string console = output.ToString();
            console.ShouldContain("INFO  Http.Connections: Listener ", Case.Sensitive);
            console.ShouldContain($"listening on http://127.0.0.1:{endPoint.Port} (HTTP/1.1)", Case.Sensitive);
            console.ShouldContain("DEBUG Web.Routing: Route GET /local-console/books", Case.Sensitive);
            console.ShouldContain("DEBUG Web.Routing: Route GET /local-console/items/{id:int}", Case.Sensitive);

            ILoggerFactory factory = application.Context.ServiceProvider.GetRequiredService<ILoggerFactory>();
            factory.Providers.ShouldHaveSingleItem().ShouldBeOfType<ConsoleLoggerProvider>();
            ILogger serverLogger = factory.Create("Assimalign.Cohesion.Web.Server");
            serverLogger.IsEnabled(LogLevel.Information).ShouldBeTrue();
            serverLogger.IsEnabled(LogLevel.Debug).ShouldBeFalse();
        }
        finally
        {
            Console.SetOut(previous);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Local console: Should preserve an application's provider and rules")]
    public async Task Build_WithALocalEntryPointAndAProvider_ShouldKeepTheApplicationLoggingAsync()
    {
        // Arrange
        WebApplicationBuilder builder = CreateEntryPointBuilder(AppEnvironment.Keys.Local);
        RecordingLoggerProvider provider = new();
        LoggerFilterRule rule = new(category: "Application", level: LogLevel.Debug);
        builder.Logging.AddProvider(provider).AddRule(rule);

        // Act
        await using WebApplication application = builder.Build();

        // Assert
        builder.Environment.IsLocal().ShouldBeTrue();
        ILoggerFactory factory = application.Context.ServiceProvider.GetRequiredService<ILoggerFactory>();
        factory.Providers.ShouldHaveSingleItem().ShouldBeSameAs(provider);
        factory.Rules.ShouldHaveSingleItem().ShouldBeSameAs(rule);
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Local console: Should leave a Production entry point without a provider")]
    public async Task Build_WithAProductionEntryPoint_ShouldHaveNoProvidersAsync()
    {
        // Arrange
        WebApplicationBuilder builder = CreateEntryPointBuilder(AppEnvironment.Keys.Production);

        // Act
        await using WebApplication application = builder.Build();

        // Assert
        builder.Environment.IsProduction().ShouldBeTrue();
        builder.Logging.HasProviders.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Local console: Should leave an options-based Local builder without a provider")]
    public async Task Build_WithLocalOptions_ShouldHaveNoProvidersAsync()
    {
        // Arrange
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Environment = AppEnvironment.Keys.Local,
        });

        // Act
        await using WebApplication application = builder.Build();

        // Assert
        builder.Logging.HasProviders.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Local console: Should leave an in-process Local entry point without a provider")]
    public async Task Build_WithALocalEnvironmentScope_ShouldHaveNoProvidersAsync()
    {
        // Arrange
        AppEnvironmentScope scope = AppEnvironmentScope.Create(new Dictionary<string, string>
        {
            [AppEnvironment.Keys.EnvironmentKey] = AppEnvironment.Keys.Local,
        }, CancellationToken.None);
        using var entered = AppEnvironment.Enter(scope);
        WebApplicationBuilder builder = WebApplication.CreateBuilder(Array.Empty<string>());

        // Act
        await using WebApplication application = builder.Build();

        // Assert
        builder.Environment.IsLocal().ShouldBeTrue();
        builder.Logging.HasProviders.ShouldBeFalse();
    }

    public void Dispose() => _contentRoot?.Delete(recursive: true);

    private WebApplicationBuilder CreateEntryPointBuilder(string environmentName, params string[] args)
    {
        _contentRoot ??= Directory.CreateTempSubdirectory("cohesion-web-local-console-");
        return new WebApplicationBuilder(new WebApplicationOptions
        {
            Environment = environmentName,
            ContentRootPath = FileSystemPath.Parse(_contentRoot.FullName),
        }, args)
        {
            DevelopmentFilesDirectory = Path.Combine(_contentRoot.FullName, "run"),
        };
    }
}
