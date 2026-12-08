using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Workloads.Tests;

public sealed class WorkloadModelTests
{
    [Fact(DisplayName = "Cohesion Test [Workloads] - Build: Should configure a project workload with its generated metadata")]
    public void Build_ProjectWorkload_ShouldConfigureDuringBuild()
    {
        var builder = CreateBuilder();
        var configured = false;
        builder.Workloads.AddProject<TestProject>("jobs", (_, workload) =>
        {
            configured = true;
            workload.Properties.Tier = "batch";
            workload.Properties.OneShot = true;
            workload.Properties.Ports.Add(new WorkloadPort("health", 8080));
            workload.Properties.Readiness = new WorkloadProbe("health", "/ready");
        });

        configured.ShouldBeFalse();
        var model = builder.Build();

        configured.ShouldBeTrue();
        var resource = model.Definitions[0].Resource.ShouldBeOfType<WorkloadResource>();
        resource.Properties.Program!.ProjectPath.ShouldBe(TestProject.Path);
        resource.Properties.Program.AssemblyName.ShouldBe(TestProject.AssemblyName);
        resource.Source.Program.ShouldBe(TestProject.AssemblyName);
        resource.Source.Tier.ShouldBe("batch");
        resource.Properties.Image.ShouldBeNull();
        resource.Properties.OneShot.ShouldBeTrue();
        resource.Properties.Readiness!.Port.ShouldBe("health");
        resource.Properties.Ports[0].Number.ShouldBe(8080);
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - Build: Should record a mount and a local output as dependencies")]
    public void Build_ImageWorkload_ShouldRecordLocalDependencies()
    {
        var builder = CreateBuilder();
        var data = new TestResource("data", new ResourceCategory("Cohesion.Storage", "volumes"));
        var upstream = new TestResource("upstream", new ResourceCategory("Test.Workloads", "services"));
        builder.AddResource(data);
        builder.AddResource(upstream);
        var remote = new ResourceOutputReference("test", "catalog", upstream.Id, "url");

        builder.Workloads.Add("jobs", "example.com/jobs:1", (context, workload) =>
        {
            workload.Properties.Stateful = true;
            workload.Properties.Mounts.Add(new WorkloadMount(data.Id, "/data"));
            workload.Properties.Settings["Upstream"] = new ResourceValue<string>.Output(new ResourceOutputReference(
                context.Tenant.Name, context.Application.Name, upstream.Id, "url"));
            workload.Properties.Settings["Catalog"] = new ResourceValue<string>.Output(remote);
            workload.Properties.Settings["Label"] = new ResourceValue<string>.Literal("jobs");
        });

        var model = builder.Build();

        var entry = model.Definitions[2];
        var resource = entry.Resource.ShouldBeOfType<WorkloadResource>();
        resource.Source.Image.ShouldBe("example.com/jobs:1");
        resource.Properties.Settings["Catalog"].ShouldBe(new ResourceValue<string>.Output(remote));
        entry.DependsOn.ShouldBe([data.Id, upstream.Id]);
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - Build: Should report a scaled stateful workload when the definition is validated")]
    public async Task Build_ScaledStatefulWorkload_ShouldRefuse()
    {
        var builder = CreateBuilder();
        builder.Workloads.Add(new WorkloadResource("jobs")
        {
            Properties = { Image = "example.com/jobs:1", Stateful = true, Replicas = 3 },
        });

        var definition = builder.Build().Definitions.ShouldHaveSingleItem().ShouldBeOfType<WorkloadResourceDefinition>();
        var context = new ResourceValidationContext();
        await definition.ValidateAsync(context);

        var diagnostic = context.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("WorkloadStatefulReplicasInvalid");
        diagnostic.Path.ShouldBe("replicas");
        diagnostic.Message.ShouldContain("at most one replica");
    }

    [Theory(DisplayName = "Cohesion Test [Workloads] - CreatePort: Should refuse an invalid name or number")]
    [InlineData("Health", 80)]
    [InlineData("health.check", 80)]
    [InlineData("health", 0)]
    [InlineData("health", 65536)]
    public void CreatePort_InvalidPort_ShouldRefuse(string name, int number)
    {
        Should.Throw<ArgumentException>(() => new WorkloadPort(name, number));
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - CreateMount: Should refuse a relative path")]
    public void CreateMount_RelativePath_ShouldRefuse()
    {
        var volume = new ResourceId("data", new ResourceCategory("Cohesion.Storage", "volumes"));

        Should.Throw<ArgumentException>(() => new WorkloadMount(volume, "data"));
    }

    private static IResourceModelBuilder CreateBuilder()
        => new ResourceModelBuilder(new ApplicationId(new TenantId("test"), "reports"));

    private sealed class TestProject : IProgramProject<WorkloadResource>
    {
        public static string Path => "Jobs/Jobs.csproj";
        public static string AssemblyName => "Test.Jobs";
    }

    private sealed class TestResource : Resource
    {
        public TestResource(ResourceName name, ResourceCategory category)
        {
            Name = name;
            Category = category;
        }

        public override ResourceName Name { get; }

        public override ResourceCategory Category { get; }
    }
}
