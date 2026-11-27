using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Configuration;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Logging;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Hosting.Tests;

public sealed class ApplicationCompositionTests
{
    private static readonly FabricApplicationTarget _platform = FabricApplicationTarget.Define("test", "Test");

    [Fact(DisplayName = "Cohesion Test [Fabric] - Configuration: Should load prefixed environment variables")]
    public async Task CreateBuilder_ScopedEnvironmentVariables_ShouldLoadConfiguration()
    {
        using var scope = AppEnvironment.Enter(AppEnvironmentScope.Create(new Dictionary<string, string>
        {
            ["COHESION_CONFIG__Fabric__Sample"] = "scoped",
        }, CancellationToken.None));

        var builder = FabricApplication.CreateBuilder("sample", _platform);
        await using var app = builder.Build();

        builder.Configuration["Fabric:Sample"].ShouldBe("scoped");
        builder.Environment.ShouldBeOfType<EnvironmentSection>();
        app.Context.Environment.Name.ShouldBe("production");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Configuration: Should load appsettings from the content root in source order")]
    public async Task CreateBuilder_AppSettings_ShouldLoadBaseAndEnvironmentFiles()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(System.IO.Path.Combine(root.FullName, "appsettings.json"),
                """{"Fabric":{"Base":"base","Environment":"base","Override":"base"}}""");
            File.WriteAllText(System.IO.Path.Combine(root.FullName, "appsettings.preview.json"),
                """{"Fabric":{"Environment":"preview","Override":"preview"}}""");
            using var scope = AppEnvironment.Enter(AppEnvironmentScope.Create(new Dictionary<string, string>
            {
                [AppEnvironment.Variables.ContentRoot] = root.FullName,
                [AppEnvironment.Variables.Environment] = "preview",
                ["COHESION_CONFIG__Fabric__Override"] = "variable",
            }, CancellationToken.None));

            var builder = FabricApplication.CreateBuilder("sample", _platform);
            await using var app = builder.Build();

            builder.Configuration["Fabric:Base"].ShouldBe("base");
            builder.Configuration["Fabric:Environment"].ShouldBe("preview");
            builder.Configuration["Fabric:Override"].ShouldBe("variable");
            app.Context.Environment.Name.ShouldBe("preview");
            app.Context.Environment.ContentRootPath.ShouldBe(FileSystemPath.Parse(root.FullName));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should register and own host composition services")]
    public async Task Build_HostComposition_ShouldRegisterAndDisposeOwnedServices()
    {
        var builder = FabricApplication.CreateBuilder("sample", _platform);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        var app = builder.Build();
        var context = ((IFabricApplication)app).Context;
        var services = context.ServiceProvider;
        var configuration = services.GetRequiredService<IConfiguration>();
        var loggerFactory = services.GetRequiredService<ILoggerFactory>();
        await using (app)
        {
            context.ShouldBeSameAs(app.Context);
            context.Name.ShouldBe(builder.Name);
            context.TargetPlatforms.ShouldBeSameAs(builder.TargetPlatforms);
            services.GetRequiredService<IHostEnvironment>().ShouldBeSameAs(app.Context.Environment);
            configuration.ShouldBeSameAs(builder.Configuration);
            services.GetRequiredService<ILoggerFactory>().ShouldBeSameAs(loggerFactory);
            loggerFactory.Create("sample").IsEnabled(LogLevel.Information).ShouldBeFalse();
        }

        Should.Throw<ObjectDisposedException>(() => configuration["Fabric:Sample"]);
        Should.Throw<ObjectDisposedException>(() => loggerFactory.Create("sample"));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should dispose configuration when composition fails")]
    public void Build_LoggingAlreadyBuilt_ShouldDisposeConfiguration()
    {
        var builder = FabricApplication.CreateBuilder("sample", _platform);
        using var loggerFactory = builder.Logging.Build();

        Should.Throw<InvalidOperationException>(() => builder.Build());

        Should.Throw<ObjectDisposedException>(() => builder.Configuration["Fabric:Sample"]);
    }
}
