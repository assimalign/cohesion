using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Application.Hosting;
using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Testing;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Networking.ResourceManager.Tests;

public sealed class CompileRefusalTests
{
    private static readonly FabricConsumerCompilation _compiler = new(typeof(CompileRefusalTests).Assembly);

    public static TheoryData<string, string, string, string, string> Cases => new()
    {
        // negative #08 08-expose-a-fabric-resource.cs
        {
            "08-expose-a-fabric-resource", "CS0029",
            """
            var app = FabricApplication.CreateBuilder("orders", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            var networkingApp = app.Environment.Application("networking", localStandIn: Projects.NetworkingAppHost);
            var publicGateway = networkingApp.Networking.GetGateway("public");

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.Networking.AddExposure(\"orders-public\", new() { Target = publicGateway });",
            "app.Networking.AddExposure(\"orders-public\", new() { Target = app.TestPrograms.Add<Projects.Program>(\"orders-api\"), Gateway = publicGateway });"
        },

        // negative #09 09-kubernetes-resource-in-portable-property.cs
        {
            "09-kubernetes-resource-in-portable-property", "CS0029",
            """
            var app = FabricApplication.CreateBuilder("orders", Platforms.TestNetwork);

            var ordersApi = app.TestPrograms.Add<Projects.Program>("orders-api");

            var policy = app.TestNetwork.AddNetworkPolicy("orders-api-ingress", new() { AppliesTo = ordersApi });

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.Networking.AddExposure(\"orders-public\", new() { Target = policy });",
            "app.Networking.AddExposure(\"orders-public\", new() { Target = ordersApi });"
        },

        // negative #12 12-declare-into-existing-application.cs
        {
            "12-declare-into-existing-application", "CS1061",
            """
            var app = FabricApplication.CreateBuilder("orders", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            var networkingApp = app.Environment.Application("networking", localStandIn: Projects.NetworkingAppHost);
            var publicGateway = networkingApp.Networking.GetGateway("public");

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "networkingApp.Networking.AddEgressGateway(\"orders-egress\");",
            "app.Networking.AddEgressGateway(\"orders-egress\");"
        },

        // negative #14 14-missing-required-property.cs
        {
            "14-missing-required-property", "CS9035",
            """
            var app = FabricApplication.CreateBuilder("orders", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.Networking.AddExposure(\"orders-public\", new() { Path = \"/api/orders\" });",
            "app.Networking.AddExposure(\"orders-public\", new() { Target = app.TestPrograms.Add<Projects.Program>(\"orders-api\") });"
        },

        // negative #30 30-composite-as-exposure-target.cs
        {
            "30-composite-as-exposure-target", "CS0029",
            """
            var app = FabricApplication.CreateBuilder("identity", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            var hub = app.TestComposites.Add("identity");

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.Networking.AddExposure(\"identity-public\", new() { Target = hub });",
            "app.Networking.AddExposure(\"identity-public\", new() { Target = app.TestPrograms.Add<Projects.Program>(\"identity-api\") });"
        },

        // negative #39 39-port-name-is-typed.cs
        {
            "39-port-name-is-typed", "CS0029",
            """
            var app = FabricApplication.CreateBuilder("orders", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            var ordersApi = app.TestPrograms.Add<Projects.Program>("orders-api");

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.Networking.AddExposure(\"orders-public\", new() { Target = ordersApi, Ports = [\"http\"] });",
            "app.Networking.AddExposure(\"orders-public\", new() { Target = ordersApi, Ports = [ordersApi.Port(\"http\")] });"
        },

        // negative #44 44-string-where-a-resource-belongs.cs
        {
            "44-string-where-a-resource-belongs", "CS0029",
            """
            var app = FabricApplication.CreateBuilder("orders", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.Networking.AddExposure(\"orders-public\", new() { Target = \"orders-api\" });",
            "app.Networking.AddExposure(\"orders-public\", new() { Target = app.TestPrograms.Add<Projects.Program>(\"orders-api\") });"
        },

        // negative #54 54-allowbind-on-an-exposure.cs
        {
            "54-allowbind-on-an-exposure", "CS0117",
            """
            var app = FabricApplication.CreateBuilder("reports", FabricApplicationTarget.Create("testlocal", "TestLocal"));
            var api = app.TestPrograms.Add<Projects.Program>("reports-api");
            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.Networking.AddExposure(\"public\", new() { Target = api, AllowBind = [\"orders\"] });",
            "app.Networking.AddExposure(\"public\", new() { Target = api });"
        },

        // negative #75 75-callback-without-the-required-argument.cs
        {
            "75-callback-without-the-required-argument", "CS1660",
            """
            var app = FabricApplication.CreateBuilder("orders", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            /* case */
                options.Path = "/api/orders";
            });

            return await app.Build().RunAsync(args);
            """,
            """
            app.Networking.AddExposure("orders-public", options =>
            {
            """,
            """
            var api = app.TestPrograms.Add<Projects.Program>("orders-api");
            app.Networking.AddExposure("orders-public", api, options =>
            {
                options.Gateway = app.Networking.AddGateway("edge", new() { Listeners = new() { ["https"] = new() { Port = 443 } } });
            """
        },

        // negative #76 76-gateway-listeners-with-no-callback.cs
        {
            "76-gateway-listeners-with-no-callback", "CS0021 CS9035",
            """
            var app = FabricApplication.CreateBuilder("orders", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.Networking.AddGateway(\"public\", new() { [\"https\"] = new() { Port = 443 } });",
            "app.Networking.AddGateway(\"public\", new() { [\"https\"] = new() { Port = 443 } }, _ => { });"
        },

    };

    [Theory(DisplayName = "Cohesion Test [Networking] - Compile: Should refuse invalid AppHost source and accept the corrected source")]
    [MemberData(nameof(Cases))]
    public async Task Compile_InvalidAppHostSource_ShouldReportExpectedErrors(
        string caseName, string expectedCodes, string program, string invalid, string corrected)
    {
        // Arrange
        var source = program.Replace("/* case */", invalid, StringComparison.Ordinal);
        var control = program.Replace("/* case */", corrected, StringComparison.Ordinal);

        // Act
        var errors = await _compiler.ErrorsAsync(source, CancellationToken.None);
        var controlErrors = await _compiler.ErrorsAsync(control, CancellationToken.None);

        // Assert
        controlErrors.ShouldBeEmpty(caseName);
        errors.Select(error => error.Id).Distinct().OrderBy(id => id, StringComparer.Ordinal)
            .ShouldBe(expectedCodes.Split(' '), Case.Sensitive, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
    }
}
