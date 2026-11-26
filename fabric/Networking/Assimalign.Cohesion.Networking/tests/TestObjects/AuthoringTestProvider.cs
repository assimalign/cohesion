using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Networking.Tests.TestObjects;

public static class AuthoringTestProvider
{
    extension(IResourceScope scope)
    {
        public ProgramSection<TestProgram, TestProgramDeclaration> TestPrograms
            => new(scope, TestProgram.Type, TestProgram.Defaults, identity => new TestProgram(identity));

        public ProgramSection<TestService, TestProgramDeclaration> TestServices
            => new(scope, TestService.Type, TestService.Defaults, identity => new TestService(identity));

        public ResourceSection<TestComposite, TestCompositeDeclaration> TestComposites
            => new(scope, "Testing.Programs/composites", null, identity => new TestComposite(identity));
    }
}

public sealed class TestProgram(ResourceIdentity identity) : ProgramResource(identity, Defaults)
{
    internal static ResourceTypeName Type => "Testing.Programs/programs";
    internal static Predefined Defaults { get; } = new()
    {
        Class = WorkloadClass.Stateless,
        Ports = [new("http", 8080)],
    };

    public static PortName Http => Defaults.Port(Type, "http");
}

public sealed class TestService(ResourceIdentity identity) : ProgramResource(identity, Defaults)
{
    internal static ResourceTypeName Type => "Testing.Services/services";
    internal static Predefined Defaults { get; } = new()
    {
        Class = WorkloadClass.Stateless,
        Ports = [new("sql", 5432, Exposure: PortExposure.Never), new("admin", 9000, Exposure: PortExposure.WhenNamed)],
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
    public static AppHostProject NetworkingAppHost { get; } = AppHostProject.Generated("Networking.AppHost.csproj");

    public sealed class Program : IProject<TestProgram>
    {
        public static string Path => "TestProgram.csproj";
    }

    public sealed class Service : IProject<TestService>
    {
        public static string Path => "TestService.csproj";
    }
}
