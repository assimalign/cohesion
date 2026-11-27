using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Fabric.Workloads.ResourceProvider.Tests.TestObjects;

public sealed class TestVolume(ResourceIdentity identity) : VolumeResource(identity)
{
    public static TestVolume Add(IFabricApplicationResourceCollection scope, string name)
        => scope.CreateResourceSection<TestVolume, TestVolumeDeclaration>(
            "Testing.Storage/volumes", null, identity => new TestVolume(identity)).Add(name);
}

public sealed class TestVolumeDeclaration : ResourceDeclaration
{
    protected override void OnDeclare(IResourceDeclarationContext context)
        => context.Tag("accessMode", "ReadWriteOnce");
}

public sealed class TestProgram(ResourceIdentity identity) : ProgramResource(identity, Defaults)
{
    private static ProgramDescriptor Defaults { get; } = new() { Class = WorkloadClass.Stateless };
}

public static class Projects
{
    private sealed class LocalAppHostProject : AppHostProject
    {
        internal LocalAppHostProject(string path) : base(path)
        {
        }
    }

    public static AppHostProject OrdersAppHost { get; } = new LocalAppHostProject("Orders.AppHost.csproj");

    public sealed class Workload : IProgramProject<Assimalign.Cohesion.Fabric.Providers.Workload>
    {
        public static string Path => "TestWorkload.csproj";
    }

    public sealed class Program : IProgramProject<TestProgram>
    {
        public static string Path => "TestProgram.csproj";
    }
}

public static class AuthoringTestProvider
{
    extension(IFabricApplicationResourceCollection scope)
    {
        public ProgramSection<TestProgram, TestProgramDeclaration> TestPrograms
            => scope.CreateProgramSection<TestProgramDeclaration, TestProgram>("Testing.Programs/programs", null, identity => new TestProgram(identity));

        public ProgramSection<TestProgram, TestStatefulProgramDeclaration> TestStatefulPrograms
            => scope.CreateProgramSection<TestStatefulProgramDeclaration, TestProgram>("Testing.Programs/statefulPrograms", null, identity => new TestProgram(identity));
    }
}

public sealed class TestProgramDeclaration : ProgramDeclaration
{
    public Scale Scale { set => SetScale(value); }

    public WorkloadHatch WorkloadHatch { set => SetHatch(value); }
}

public sealed class TestStatefulProgramDeclaration : ProgramDeclaration
{
    public StatefulWorkloadHatch WorkloadHatch { set => SetHatch(value); }
}
