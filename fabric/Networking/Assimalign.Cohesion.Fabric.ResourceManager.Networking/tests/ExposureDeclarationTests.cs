using System;

using Assimalign.Cohesion.Fabric.Application.Hosting;
using Assimalign.Cohesion.Fabric.Application.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.ResourceManager.Networking.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Networking.Tests;

public sealed class ExposureDeclarationTests
{
    // guards #18 callback-overload-without-a-callback
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should declare from target for callback omitted")]
    public void AddExposure_CallbackOmitted_ShouldDeclareFromTarget()
    {
        // Arrange
        var app = CreateApp();
        var site = AddProgram(app, "site");

        // Act
        var exposure = app.Networking.AddExposure("public", site);

        // Assert
        exposure.Name.ShouldBe("public");
    }

    // guards #42 port-of-another-type
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should refuse port from different type")]
    public void AddExposure_PortFromDifferentType_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("public", new()
            {
                Target = AddProgram(app),
                Ports = [TestService.Sql],
            }));

        // Assert
        exception.Message.ShouldBe(
            "'public': port 'sql' of Testing.Services/services is not a port of the target 'api' "
            + "(Testing.Programs/programs). Its ports are: http. Write a port of the target itself: Ports = "
            + "[target.Port(\"name\")].");
    }

    // guards #43 path-without-slash
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should refuse relative path")]
    public void AddExposure_RelativePath_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("public", new()
            {
                Target = AddProgram(app),
                Gateway = AddGateway(app),
                Path = "api/reports",
            }));

        // Assert
        exception.Message.ShouldBe(
            "'public': Path = \"api/reports\" is not a path. Start it with \"/\": Path = \"/api/reports\".");
    }

    // guards #44 strip-prefix-without-a-path
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should refuse strip prefix without path")]
    public void AddExposure_StripPrefixWithoutPath_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("public", new()
            {
                Target = AddProgram(app),
                Gateway = AddGateway(app),
                StripPrefix = true,
            }));

        // Assert
        exception.Message.ShouldBe(
            "'public': StripPrefix = true has no prefix to strip. Write Path = \"/something\", or remove it.");
    }

    // guards #45 route-without-a-gateway
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should refuse route without gateway")]
    public void AddExposure_RouteWithoutGateway_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("public", new()
            {
                Target = AddProgram(app),
                Path = "/api/reports",
            }));

        // Assert
        exception.Message.ShouldBe(
            "'public': Host, Path and StripPrefix route on a gateway. Add Gateway = ..., or remove them.");
    }

    // guards #60 exposure-of-a-type-with-no-exposable-port
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should refuse target has no default port")]
    public void AddExposure_TargetHasNoDefaultPort_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var tunnel = app.TestServices.Add<Projects.Service>("site-vpn");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("vpn", new() { Target = tunnel }));

        // Assert
        exception.Message.ShouldBe(
            "'vpn': the type of 'site-vpn' marks no port as exposable, so there is nothing to expose by default. "
            + "Name the ports: Ports = [target.Port(\"name\")]. Its ports are: sql, admin.");
    }

    // guards #61 exposure-names-a-port-the-type-keeps-off-exposures
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should refuse port never exposable")]
    public void AddExposure_PortNeverExposable_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var tunnel = app.TestServices.Add<Projects.Service>("site-vpn");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("vpn", new()
            {
                Target = tunnel,
                Ports = [tunnel.Port("sql")],
            }));

        // Assert
        exception.Message.ShouldBe(
            "'vpn': the type of 'site-vpn' keeps port 'sql' off every exposure. Remove it from Ports.");
    }

    // guards #62 exposure-of-a-low-level-workload-that-names-no-port
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should refuse low level ports omitted")]
    public void AddExposure_LowLevelPortsOmitted_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var job = app.Workloads.AddWorkload("job", new()
        {
            Image = "example.com/job:1",
            Ports = [new("http", 8080)],
        });

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("job-internal", new() { Target = job }));

        // Assert
        exception.Message.ShouldBe(
            "'job-internal': the type of 'job' marks no port as exposable, so there is nothing to expose by "
            + "default. Name the ports: Ports = [target.Port(\"name\")]. Its ports are: http.");
    }

    // guards #119 exposure-port-twice
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should refuse duplicate port")]
    public void AddExposure_DuplicatePort_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("public", new()
            {
                Target = AddProgram(app),
                Ports = [TestProgram.Http, TestProgram.Http],
            }));

        // Assert
        exception.Message.ShouldBe("'public': port 'http' is written twice in Ports. Keep one of the two.");
    }

    // guards #120 exposure-with-empty-ports
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should refuse empty port list")]
    public void AddExposure_EmptyPortList_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("public", new()
            {
                Target = AddProgram(app),
                Ports = [],
            }));

        // Assert
        exception.Message.ShouldBe(
            "'public': Ports = [] exposes nothing. Remove Ports to expose the ports the type marks as exposable, or "
            + "name them: Ports = [target.Port(\"name\")]. Its ports are: http.");
    }

    // guards #123 two-exposures-on-one-route
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should refuse duplicate route")]
    public void AddExposure_DuplicateRoute_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var edge = AddGateway(app);
        app.Networking.AddExposure("first", new()
        {
            Target = AddProgram(app),
            Gateway = edge,
            Path = "/api",
        });

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("second", new()
            {
                Target = AddProgram(app, "other"),
                Gateway = edge,
                Path = "/api",
            }));

        // Assert
        exception.Message.ShouldBe(
            "'second': exposure 'first' already takes host (any) path /api on gateway 'edge'. A host and a path is "
            + "one route: change Host or Path.");
    }

    // guards #124 visibility-on-a-gateway-exposure
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should refuse visibility on gateway route")]
    public void AddExposure_VisibilityOnGatewayRoute_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("public", new()
            {
                Target = AddProgram(app),
                Gateway = AddGateway(app),
                Visibility = ExposureVisibility.Public,
            }));

        // Assert
        exception.Message.ShouldBe(
            "'public': Visibility says who reaches an address of the exposure's own, and this one is on a gateway, "
            + "whose listener decides. Remove Visibility.");
    }

    // guards #183 exposure-with-no-ports-takes-the-exposable-ports-only
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should use only default ports for ports omitted")]
    public void AddExposure_PortsOmitted_ShouldUseOnlyDefaultPorts()
    {
        // Arrange
        var app = CreateApp("orders");
        var api = app.TestPrograms.Add<Projects.Program>("orders-api", new()
        {
            WorkloadHatch = new() { Ports = [new("metrics", 9090)] },
        });
        var networking = app.Environment.Application("networking", localStandIn: Projects.NetworkingAppHost);
        var gateway = networking.Networking.GetGateway("public");

        // Act
        app.Networking.AddExposure("orders-public", new() { Target = api, Gateway = gateway, Path = "/api/orders" });

        // Assert
        DeclaredApplication.Capture(app).Describe("orders-public").ShouldContain("ports http (the type's exposable ports)", Case.Sensitive);
    }

    // guards #184 exposure-takes-an-extra-port-when-it-names-it
    [Fact(DisplayName = "Cohesion Test [Networking] - AddExposure: Should include it for extra port explicitly named")]
    public void AddExposure_ExtraPortExplicitlyNamed_ShouldIncludeIt()
    {
        // Arrange
        var app = CreateApp("orders");
        var api = app.TestPrograms.Add<Projects.Program>("orders-api", new()
        {
            WorkloadHatch = new() { Ports = [new("metrics", 9090)] },
        });

        // Act
        app.Networking.AddExposure("orders-metrics", new() { Target = api, Ports = [api.Port("metrics")] });

        // Assert
        DeclaredApplication.Capture(app).Describe("orders-metrics").ShouldContain("ports metrics (AppHost)", Case.Sensitive);
    }

    private static FabricApplicationBuilder CreateApp(string name = "reports")
        => FabricApplication.CreateBuilder(name, AuthoringTestPlatform.Local);

    private static TestProgram AddProgram(FabricApplicationBuilder app, string name = "api")
        => app.TestPrograms.Add<Projects.Program>(name);

    private static Gateway AddGateway(FabricApplicationBuilder app)
        => app.Networking.AddGateway("edge", new() { Listeners = new() { ["https"] = new() { Port = 443 } } });
}
