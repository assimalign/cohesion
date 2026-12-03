using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Testing;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Hosting.Tests;

public sealed class CompileRefusalTests
{
    private static readonly FabricConsumerCompilation _compiler = new(typeof(CompileRefusalTests).Assembly);

    public static TheoryData<string, string, string, string, string> Cases => new()
    {
        // negative #02 02-member-written-twice-in-an-object.cs
        {
            "02-member-written-twice-in-an-object", "CS1912",
            """
            var app = FabricApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.TestPrograms.Add<Projects.Program>(\"orders-api\", new() { Scale = 2, Scale = 3 });",
            "app.TestPrograms.Add<Projects.Program>(\"orders-api\", new() { Scale = 3 });"
        },

        // negative #03 03-kubernetes-output-in-portable-property.cs
        {
            "03-kubernetes-output-in-portable-property", "CS0029",
            """
            var app = FabricApplication.CreateBuilder("networking", Platforms.InProcess, Platforms.TestCluster);

            var publicTls = new TestClusterOutput("secretName", "public-tls");

            app.TestPrograms.Add<Projects.Program>("public-dns", new()
            {
            /* case */
            });

            return await app.Build().RunAsync(args);
            """,
            "    Settings = new() { [\"Tls:SecretName\"] = publicTls },",
            "    Settings = new() { [\"Tls:SecretName\"] = app.Environment.Parameter(\"publicTls\") },"
        },

        // negative #04 04-wrong-project-kind.cs
        {
            "04-wrong-project-kind", "CS0311",
            """
            var app = FabricApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.TestPrograms.Add<Projects.Store>(\"orders-api\", new() { Scale = 3 });",
            "app.TestPrograms.Add<Projects.Program>(\"orders-api\", new() { Scale = 3 });"
        },

        // negative #05 05-missing-project.cs
        {
            "05-missing-project", "CS0411",
            """
            var app = FabricApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.TestPrograms.Add(\"orders-api\", new() { Scale = 3 });",
            "app.TestPrograms.Add<Projects.Program>(\"orders-api\", new() { Scale = 3 });"
        },

        // negative #11 11-secret-outside-settings.cs
        {
            "11-secret-outside-settings", "CS0029",
            """
            var app = FabricApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.TestCluster);

            var ordersApi = app.TestPrograms.Add<Projects.Program>("orders-api");

            var egress = app.Networking.AddEgressGateway("egress");

            app.Networking.AddEgressRule("payments", new()
            {
                From = ordersApi,
                Through = egress,
            /* case */
                Port = 443,
            });

            return await app.Build().RunAsync(args);
            """,
            "    Host = app.Environment.Secret(\"paymentsHost\"),",
            "    Host = app.Environment.Parameter(\"paymentsHost\"),"
        },

        // negative #13 13-stand-in-must-be-an-apphost.cs
        {
            "13-stand-in-must-be-an-apphost", "CS0119",
            """
            var app = FabricApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "var usersApp = app.Environment.Application(\"users\", localStandIn: Projects.Program);",
            "var usersApp = app.Environment.Application(\"users\", localStandIn: Projects.UsersAppHost);"
        },

        // negative #15 15-read-before-declared.cs
        {
            "15-read-before-declared", "CS0841",
            """
            var app = FabricApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            """
            var ordersApi = app.TestPrograms.Add<Projects.Program>("orders-api", new()
            {
                Settings = new() { ["ConnectionStrings:Orders"] = ordersDb.ConnectionSecret },
            });

            var ordersDb = app.TestStores.Add<Projects.Store>("orders-db");
            """,
            """
            var ordersDb = app.TestStores.Add<Projects.Store>("orders-db");

            var ordersApi = app.TestPrograms.Add<Projects.Program>("orders-api", new()
            {
                Settings = new() { ["ConnectionStrings:Orders"] = ordersDb.ConnectionSecret },
            });
            """
        },

        // negative #16 16-widen-platforms-later.cs
        {
            "16-widen-platforms-later", "CS1061",
            """
            var third = FabricApplicationTarget.Create("third", "Third");
            /* case */

            return await app.Build().RunAsync(args);
            """,
            """
            var app = FabricApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.TestCluster);

            app.TargetPlatforms.Add(third);
            """,
            "var app = FabricApplication.CreateBuilder(\"orders\", Platforms.InProcess, Platforms.TestCluster, third);"
        },

        // negative #18 18-no-platform.cs
        {
            "18-no-platform", "CS7036",
            """
            /* case */

            return await app.Build().RunAsync(args);
            """,
            "var app = FabricApplication.CreateBuilder(\"reports\");",
            "var app = FabricApplication.CreateBuilder(\"reports\", Platforms.InProcess);"
        },

        // negative #19 19-missing-stand-in.cs
        {
            "19-missing-stand-in", "CS7036",
            """
            var app = FabricApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "var identityApp = app.Environment.Application(\"identity\");",
            "var identityApp = app.Environment.Application(\"identity\", localStandIn: Projects.UsersAppHost);"
        },

        // negative #21 21-bare-brace-on-a-list.cs
        {
            "21-bare-brace-on-a-list", "COHFAB101 CS0154 CS1061",
            """
            var app = FabricApplication.CreateBuilder("networking", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.Networking.AddEgressGateway(\"egress\", new() { AllowBind = { \"orders\" } });",
            "app.Networking.AddEgressGateway(\"egress\", new() { AllowBind = [\"orders\"] });"
        },

        // negative #36 36-new-for-a-list.cs
        {
            "36-new-for-a-list", "COHFAB102 CS1061 CS1729",
            """
            var app = FabricApplication.CreateBuilder("networking", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.Networking.AddEgressGateway(\"egress\", new() { AllowBind = new() { \"orders\" } });",
            "app.Networking.AddEgressGateway(\"egress\", new() { AllowBind = [\"orders\"] });"
        },

        // negative #37 37-range-for-scale.cs
        {
            "37-range-for-scale", "CS0029",
            """
            var app = FabricApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.TestPrograms.Add<Projects.Program>(\"orders-api\", new() { Scale = 3..10 });",
            "app.TestPrograms.Add<Projects.Program>(\"orders-api\", new() { Scale = Scale.Between(3, 10) });"
        },

        // negative #43 43-two-vendors-one-section-name.cs
        {
            "43-two-vendors-one-section-name", "CS9339",
            """
            var app = FabricApplication.CreateBuilder("reports", Platforms.InProcess, Platforms.TestCluster);

            app.TestPrograms.Add<Projects.Program>("sessions");

            return await app.Build().RunAsync(args);

            namespace Assimalign.Cohesion.Fabric.Providers
            {
                public static class OtherProviderExtensions
                {
                    extension(IFabricApplicationResourceCollection scope)
                    {
            /* case */
                    }
                }
            }
            """,
            "            public WorkloadsSection TestPrograms => scope.Workloads;",
            "            public WorkloadsSection OtherPrograms => scope.Workloads;"
        },

        // negative #45 45-new-for-a-value.cs
        {
            "45-new-for-a-value", "CS1729",
            """
            var app = FabricApplication.CreateBuilder("reports", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.TestPrograms.Add<Projects.Program>(\"reports-api\", new() { Scale = new() });",
            "app.TestPrograms.Add<Projects.Program>(\"reports-api\", new() { Scale = 2 });"
        },

        // negative #47 47-platform-written-by-hand.cs
        {
            "47-platform-written-by-hand", "CS1729",
            """
            /* case */

            return await app.Build().RunAsync(args);
            """,
            "var app = FabricApplication.CreateBuilder(\"reports\", new(\"nomad\"));",
            "var app = FabricApplication.CreateBuilder(\"reports\", Platforms.InProcess);"
        },

        // negative #48 48-kept-list-for-a-list.cs
        {
            "48-kept-list-for-a-list", "COHFAB102 CS0029",
            """
            var app = FabricApplication.CreateBuilder("reports", Platforms.InProcess, Platforms.TestCluster);

            System.Collections.Generic.List<string> binders = ["orders"];
            /* case */
            binders.Add("late");

            return await app.Build().RunAsync(args);
            """,
            "app.Networking.AddEgressGateway(\"egress\", new() { AllowBind = binders });",
            "app.Networking.AddEgressGateway(\"egress\", new() { AllowBind = [.. binders] });"
        },

        // negative #49 49-brackets-for-a-map.cs
        {
            "49-brackets-for-a-map", "COHFAB102 CS9174",
            """
            var app = FabricApplication.CreateBuilder("reports", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.TestPrograms.Add<Projects.Program>(\"reports-api\", new() { Settings = [] });",
            "app.TestPrograms.Add<Projects.Program>(\"reports-api\", new() { Settings = new() { [\"Mode\"] = \"on\" } });"
        },

        // negative #55 55-add-on-the-application.cs
        {
            "55-add-on-the-application", "COHFAB103 CS0117 CS0119 CS1061",
            """
            var app = FabricApplication.CreateBuilder("reports", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.Add(\"reports-db\", new WorkloadDeclaration { Project = Projects.Store });",
            "app.Workloads.AddWorkload<Projects.Workload>(\"reports-db\");"
        },

        // negative #56 56-null-for-no-lock.cs
        {
            "56-null-for-no-lock", "CS0037",
            """
            var app = FabricApplication.CreateBuilder("reports", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.TestPrograms.Add<Projects.Program>(\"reports-api\", new() { Lock = null });",
            "app.TestPrograms.Add<Projects.Program>(\"reports-api\", new() { Lock = ResourceLock.ReadOnly });"
        },

        // negative #57 57-merged-value-as-a-host.cs
        {
            "57-merged-value-as-a-host", "CS0029",
            """
            var app = FabricApplication.CreateBuilder("reports", Platforms.InProcess, Platforms.TestCluster);
            var api = app.TestPrograms.Add<Projects.Program>("reports-api");
            /* case */
            var edge = app.Networking.AddGateway("edge", new()
            {
                Listeners = new() { ["https"] = new() { Port = 443 } },
            });
            app.Networking.AddExposure("public", new()
            {
                Target = api,
                Gateway = edge,
                Host = host,
            });

            return await app.Build().RunAsync(args);
            """,
            "Assimalign.Cohesion.Fabric.ResourceModel.FabricValue<string> host = \"reports.example.com\";",
            "PortableValue<string> host = \"reports.example.com\";"
        },

        // negative #62 62-read-a-reference-as-a-value.cs
        {
            "62-read-a-reference-as-a-value", "CS0029",
            """
            var app = FabricApplication.CreateBuilder("reports", Platforms.InProcess, Platforms.TestCluster);
            var api = app.TestPrograms.Add<Projects.Program>("reports-api");
            /* case */

            return await app.Build().RunAsync(args);
            """,
            "string url = api.Url;",
            "PortableValue<string> url = api.Url;"
        },

        // negative #63 63-custom-role-as-a-base.cs
        {
            "63-custom-role-as-a-base", "CS0029",
            """
            var app = FabricApplication.CreateBuilder("reports", Platforms.InProcess, Platforms.TestCluster);

            var keeper = app.Authorization.AddRoleDefinition("reports-db-keeper", new()
            {
                Description = "Operate reports-db and grow its volume.",
                BasedOn = PredefinedRole.TestStoreOperator,
                Permissions = [Permission.TestStorageWrite],
            });
            var backup = app.Authorization.AddRoleDefinition("reports-db-backup", new()
            {
                Description = "What the keeper does, and a backup on request.",
            /* case */
                Permissions = [Permission.TestStoreRead],
            });

            app.TestStores.Add<Projects.Store>("reports-db");

            return await app.Build().RunAsync(args);
            """,
            "    BasedOn = keeper,",
            "    BasedOn = PredefinedRole.TestStoreOperator,"
        },

        // negative #64 64-permission-as-text.cs
        {
            "64-permission-as-text", "CS0029",
            """
            var app = FabricApplication.CreateBuilder("reports", Platforms.InProcess, Platforms.TestCluster);

            var keeper = app.Authorization.AddRoleDefinition("reports-db-keeper", new()
            {
                Description = "Operate reports-db and grow its volume.",
                BasedOn = PredefinedRole.TestStoreOperator,
            /* case */
            });

            app.TestStores.Add<Projects.Store>("reports-db");

            return await app.Build().RunAsync(args);
            """,
            "    Permissions = [\"Testing.Stores/stores/storage/write\"],",
            "    Permissions = [Permission.TestStorageWrite],"
        },

        // negative #65 65-guarded-permission.cs
        {
            "65-guarded-permission", "CS0117",
            """
            var app = FabricApplication.CreateBuilder("reports", Platforms.InProcess, Platforms.TestCluster);

            var admin = app.Authorization.AddRoleDefinition("reports-admin", new()
            {
                Description = "Read reports and hand out any right.",
                BasedOn = PredefinedRole.Reader,
            /* case */
            });

            app.TestPrograms.Add<Projects.Program>("reports-api");

            return await app.Build().RunAsync(args);
            """,
            "    Permissions = [Permission.AuthorizationEscalate],",
            "    Permissions = [Permission.TestSettingsWrite],"
        },

        // negative #67 67-role-definition-without-a-description.cs
        {
            "67-role-definition-without-a-description", "CS9035",
            """
            var app = FabricApplication.CreateBuilder("reports", Platforms.InProcess, Platforms.TestCluster);

            var keeper = app.Authorization.AddRoleDefinition("reports-db-keeper", new()
            {
            /* case */
                BasedOn = PredefinedRole.TestStoreOperator,
                Permissions = [Permission.TestStorageWrite],
            });

            app.TestStores.Add<Projects.Store>("reports-db");

            return await app.Build().RunAsync(args);
            """,
            "",
            "    Description = \"Operate the store.\","
        },

        // negative #69 69-assignment-of-a-role-that-is-no-longer-defined.cs
        {
            "69-assignment-of-a-role-that-is-no-longer-defined", "CS0103",
            """
            var app = FabricApplication.CreateBuilder("reports", Platforms.InProcess, Platforms.TestCluster);

            /* case */
            app.TestStores.Add<Projects.Store>("reports-db", new()
            {
                RoleAssignments = [new(reportsDbKeeper, Principal.Group("reports-dba"))],
            });

            return await app.Build().RunAsync(args);
            """,
            "",
            "var reportsDbKeeper = PredefinedRole.Operator;"
        },

        // negative #73 73-hub-above-the-database-it-names.cs
        {
            "73-hub-above-the-database-it-names", "CS0841",
            """
            var app = FabricApplication.CreateBuilder("identity", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            """
            app.TestReferences.Add("identity", new()
            {
                Database = identityDb,
            });

            var identityDb = app.TestStores.Add<Projects.Store>("identity-db");
            """,
            """
            var identityDb = app.TestStores.Add<Projects.Store>("identity-db");

            app.TestReferences.Add("identity", new()
            {
                Database = identityDb,
            });
            """
        },

        // negative #74 74-callback-without-the-type-argument.cs
        {
            "74-callback-without-the-type-argument", "CS0411",
            """
            var app = FabricApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.TestCluster);

            /* case */
            {
                options.Scale = 3;
            });

            return await app.Build().RunAsync(args);
            """,
            "app.TestPrograms.Add(\"orders-api\", options =>",
            "app.TestPrograms.Add<Projects.Program>(\"orders-api\", options =>"
        },

        // negative #77 77-apphost-project-as-a-type-argument.cs
        {
            "77-apphost-project-as-a-type-argument", "CS0426",
            """
            var app = FabricApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.TestPrograms.Add<Projects.OrdersAppHost>(\"orders-api\");",
            "app.TestPrograms.Add<Projects.Program>(\"orders-api\");"
        },

        // negative #78 78-type-argument-with-no-project-type.cs
        {
            "78-type-argument-with-no-project-type", "CS0311",
            """
            var app = FabricApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.TestCluster);

            /* case */

            return await app.Build().RunAsync(args);
            """,
            "app.TestPrograms.Add<TestProgram>(\"orders-api\");",
            "app.TestPrograms.Add<Projects.Program>(\"orders-api\");"
        },

    };

    [Theory(DisplayName = "Cohesion Test [Fabric] - Compile: Should refuse invalid AppHost source and accept the corrected source")]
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
            "21-bare-brace-on-a-list" => "After the = of a list write [first, second], or [.. kept] to copy a kept collection. A declaration is written once and is not read back or changed on a later line.",
            "36-new-for-a-list" => "A list is written in brackets: [first, second]. new() is for a block or a map.",
            "48-kept-list-for-a-list" => "A kept collection is copied when the declaration is written, so a later change to it would be ignored: write [.. kept] to make the copy visible.",
            "49-brackets-for-a-map" => "A map is written new() { [\"key\"] = value }. Brackets are for a list.",
            "55-add-on-the-application" => "A resource is declared through its section: app.Web.Add<Projects.X>(name, new() { ... }), app.Database.Add<Projects.X>(name, new() { ... }), app.Networking.AddExposure(name, new() { ... }).",
            _ => null
        };
        if (expectedMessage is not null)
        {
            errors.Where(error => error.Id.StartsWith("COHFAB", StringComparison.Ordinal)).ShouldHaveSingleItem()
                .GetMessage().ShouldBe(expectedMessage);
        }
    }
}
