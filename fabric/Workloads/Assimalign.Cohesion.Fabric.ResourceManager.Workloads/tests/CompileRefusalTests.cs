using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Application.Hosting;
using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Testing;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Workloads.Tests;

public sealed class CompileRefusalTests
{
    private static readonly FabricConsumerCompilation _compiler = new(typeof(CompileRefusalTests).Assembly);

    public static TheoryData<string, string, string, string, string> Cases => new()
    {
        // negative #06 06-hatch-cannot-change-what-the-type-owns.cs
        {
            "06-hatch-cannot-change-what-the-type-owns", "CS0117",
            """
            var app = FabricApplication.CreateBuilder("orders", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            app.TestStatefulPrograms.Add<Projects.Program>("orders-db", new()
            {
            /* case */
            });

            return await app.Build().RunAsync(args);
            """,
            "    WorkloadHatch = new() { Stateful = false },",
            "    WorkloadHatch = new() { Ports = [new(\"sql\", 5432)] },"
        },

        // negative #31 31-gateway-as-a-mount.cs
        {
            "31-gateway-as-a-mount", "CS1503",
            """
            var app = FabricApplication.CreateBuilder("orders", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            FabricResource publicGateway = null!;

            app.Workloads.AddWorkload("tool", new()
            {
                Image = "example.com/tool:1",
                Stateful = true,
            /* case */
            });

            return await app.Build().RunAsync(args);
            """,
            "    Mounts = [new(publicGateway, \"/data\")],",
            "    Mounts = [new(TestVolume.Add(app, \"data\"), \"/data\")],"
        },

        // negative #33 33-hatch-does-not-repeat-scale.cs
        {
            "33-hatch-does-not-repeat-scale", "CS0117",
            """
            var app = FabricApplication.CreateBuilder("orders", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            app.TestPrograms.Add<Projects.Program>("orders-api", new()
            {
                Scale = 2,
            /* case */
            });

            return await app.Build().RunAsync(args);
            """,
            "    WorkloadHatch = new() { Scale = 3 },",
            "    WorkloadHatch = new() { Ports = [new(\"metrics\", 9090)] },"
        },

        // negative #34 34-hatch-instances-on-a-type-with-scale.cs
        {
            "34-hatch-instances-on-a-type-with-scale", "CS0117",
            """
            var app = FabricApplication.CreateBuilder("orders", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            app.TestPrograms.Add<Projects.Program>("orders-api", new()
            {
            /* case */
            });

            return await app.Build().RunAsync(args);
            """,
            "    WorkloadHatch = new() { Instances = 3 },",
            "    WorkloadHatch = new() { Ports = [new(\"metrics\", 9090)] },"
        },

        // negative #50 50-area-project-for-a-low-level-workload.cs
        {
            "50-area-project-for-a-low-level-workload", "CS0311",
            """
            var app = FabricApplication.CreateBuilder("reports", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.Workloads.AddWorkload<Projects.Program>(\"job\");",
            "app.Workloads.AddWorkload<Projects.Workload>(\"job\");"
        },

        // negative #51 51-apphost-project-for-a-low-level-workload.cs
        {
            "51-apphost-project-for-a-low-level-workload", "CS0426",
            """
            var app = FabricApplication.CreateBuilder("reports", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.Workloads.AddWorkload<Projects.OrdersAppHost>(\"job\");",
            "app.Workloads.AddWorkload<Projects.Workload>(\"job\");"
        },

        // negative #58 58-storage-on-a-low-level-workload.cs
        {
            "58-storage-on-a-low-level-workload", "COHFAB104 CS0117",
            """
            var app = FabricApplication.CreateBuilder("reports", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            app.Workloads.AddWorkload("job", new()
            {
                Image = "example.com/job:1",
                Stateful = true,
            /* case */
            });

            return await app.Build().RunAsync(args);
            """,
            "    Storage = \"10Gi\",",
            "    Mounts = [new(TestVolume.Add(app, \"data\"), \"/data\")],"
        },

        // negative #66 66-operable-settings-on-a-low-level-workload.cs
        {
            "66-operable-settings-on-a-low-level-workload", "COHFAB104 CS0117",
            """
            var app = FabricApplication.CreateBuilder("reports", FabricApplicationTarget.Create("testlocal", "TestLocal"));

            app.Workloads.AddWorkload("job", new()
            {
                Image = "example.com/job:1",
                Settings = new() { ["Export:BatchSize"] = "500" },
            /* case */
            });

            return await app.Build().RunAsync(args);
            """,
            "    OperableSettings = [\"Export:*\"],",
            ""
        },

    };

    [Theory(DisplayName = "Cohesion Test [Workloads] - Compile: Should refuse invalid AppHost source and accept the corrected source")]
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

        var expectedMessage = caseName switch
        {
            "58-storage-on-a-low-level-workload" => "A low-level workload has no Storage member. Declare a volume with app.Storage.AddVolume(name, new() { Size = \"10Gi\" }) and mount it: Stateful = true, Mounts = [new(volume, \"/var/lib/data\")].",
            "66-operable-settings-on-a-low-level-workload" => "A low-level workload has no OperableSettings member: what a setting does there depends on an image the ResourceManager knows nothing about. Changing one of its settings takes the type's write permission, or a deploy.",
            _ => null
        };
        if (expectedMessage is not null)
        {
            errors.Where(error => error.Id == "COHFAB104").ShouldHaveSingleItem().GetMessage()
                .ShouldBe(expectedMessage);
        }
    }
}
