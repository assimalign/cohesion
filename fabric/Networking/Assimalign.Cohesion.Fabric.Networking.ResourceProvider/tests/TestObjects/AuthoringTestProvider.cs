using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Fabric.Networking.ResourceProvider.Tests.TestObjects;

public static class AuthoringTestProvider
{
    extension(IFabricApplicationResourceCollection scope)
    {
        public ProgramSection<TestProgram, TestProgramDeclaration> TestPrograms
            => scope.CreateProgramSection<TestProgramDeclaration, TestProgram>(TestProgram.Type, TestProgram.Defaults, identity => new TestProgram(identity));

        public ProgramSection<TestService, TestProgramDeclaration> TestServices
            => scope.CreateProgramSection<TestProgramDeclaration, TestService>(TestService.Type, TestService.Defaults, identity => new TestService(identity));

        public ResourceSection<TestComposite, TestCompositeDeclaration> TestComposites
            => scope.CreateResourceSection<TestComposite, TestCompositeDeclaration>("Testing.Programs/composites", null, identity => new TestComposite(identity));
    }
}

public sealed class TestProgram(ResourceIdentity identity) : ProgramResource(identity, Defaults)
{
    internal static ResourceTypeName Type => "Testing.Programs/programs";
    internal static ProgramDescriptor Defaults { get; } = new()
    {
        Class = WorkloadClass.Stateless,
        Ports = [new("http", 8080)],
    };

    public static PortName Http => Defaults.Port(Type, "http");
}

public sealed class TestService(ResourceIdentity identity) : ProgramResource(identity, Defaults)
{
    internal static ResourceTypeName Type => "Testing.Services/services";
    internal static ProgramDescriptor Defaults { get; } = new()
    {
        Class = WorkloadClass.Stateless,
        Ports = [new("sql", 5432, Exposure: ProgramPortExposure.Never), new("admin", 9000, Exposure: ProgramPortExposure.WhenNamed)],
    };

    public static PortName Sql => Defaults.Port(Type, "sql");
}

public sealed class TestProgramDeclaration : ProgramDeclaration
{
    public WorkloadHatch WorkloadHatch { set => SetHatch(value); }
}

public sealed class TestComposite(ResourceIdentity identity) : PhysicalResource(identity);

public sealed class TestCompositeDeclaration : ResourceDeclaration
{
    protected override void OnDeclare(IResourceDeclarationContext context) => context.ReportComposite("front", "back");
}

public static class Projects
{
    private sealed class LocalAppHostProject : AppHostProject
    {
        internal LocalAppHostProject(string path) : base(path)
        {
        }
    }

    public static AppHostProject NetworkingAppHost { get; } = new LocalAppHostProject("Networking.AppHost.csproj");

    public sealed class Program : IProgramProject<TestProgram>
    {
        public static string Path => "TestProgram.csproj";
    }

    public sealed class Service : IProgramProject<TestService>
    {
        public static string Path => "TestService.csproj";
    }
}
