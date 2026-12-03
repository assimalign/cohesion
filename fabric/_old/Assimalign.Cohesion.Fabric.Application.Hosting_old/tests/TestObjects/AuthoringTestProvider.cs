using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects;

public static partial class AuthoringTestProvider
{
    extension(IFabricResourceCollection scope)
    {
        public ProgramSection<TestProgram, TestProgramDeclaration> TestPrograms
            => scope.CreateProgramSection<TestProgramDeclaration, TestProgram>(TestProgram.Type, TestProgram.Defaults, identity => new TestProgram(identity));

        public ProgramSection<TestStore, TestStoreDeclaration> TestStores
            => scope.CreateProgramSection<TestStoreDeclaration, TestStore>(TestStore.Type, TestStore.Defaults, identity => new TestStore(identity));

        public ProgramSection<TestTunnel, TestTunnelDeclaration> TestTunnel
            => scope.CreateProgramSection<TestTunnelDeclaration, TestTunnel>(TestTunnel.Type, TestTunnel.Defaults, identity => new TestTunnel(identity));

        public ResourceSection<TestDependentResource, TestReferenceDeclaration> TestReferences
            => scope.CreateResourceSection<TestDependentResource, TestReferenceDeclaration>("Testing.References/resources", null, identity => new TestDependentResource(identity));
    }

    extension(ExternalApplication application)
    {
        public ExternalResourceSection<TestStore> TestStores
            => ((IExternalApplicationResourceCollection)application).CreateExternalResourceSection(TestStore.Type, identity => new TestStore(identity));
    }

    extension(PredefinedRole)
    {
        /// <summary>Gets the predefined operator role for test stores.</summary>
        public static PredefinedRole TestStoreOperator => PredefinedRole.Create("Testing.Stores", "Operator");
    }

    extension(Permission)
    {
        /// <summary>Gets the permission to write storage on a test store.</summary>
        public static Permission TestStorageWrite => Permission.Create(TestStore.Type, "storage/write");

        /// <summary>Gets the permission to read a test store.</summary>
        public static Permission TestStoreRead => Permission.Create(TestStore.Type, "read");

        /// <summary>Gets the permission to write settings on a test program.</summary>
        public static Permission TestSettingsWrite => Permission.Create(TestProgram.Type, "settings/write");
    }
}

public sealed class TestProgram(ResourceIdentity identity) : ProgramResource(identity, Defaults)
{
    internal static ResourceTypeName Type => "Testing.Programs/programs";
    internal static ProgramDescriptor Defaults { get; } = new()
    {
        Class = WorkloadClass.Stateless,
        HasScale = true,
        Ports = [new("http", 8080)],
    };

    public Output<string> Url => OutputOf<string>("url");
}

public sealed class TestProgramDeclaration : ProgramDeclaration
{
    public Scale Scale
    {
        set
        {
            Wrote();
            SetScale(value);
        }
    }

    public Settings Settings
    {
        set
        {
            Wrote();
            SetSettings(value);
        }
    }

    public WorkloadHatch WorkloadHatch
    {
        set
        {
            Wrote();
            SetHatch(value);
        }
    }

    public DeclarationList<string> OperableSettings
    {
        set
        {
            Wrote();
            SetOperableSettings(value);
        }
    }

    protected override IReadOnlyList<string> ReservedSettings => ["Authentication", "Cors"];

    protected override IReadOnlyList<string> OperableByType => ["Cors:*"];
}

public sealed class TestStore(ResourceIdentity identity) : ProgramResource(identity, Defaults)
{
    internal static ResourceTypeName Type => "Testing.Stores/stores";
    internal static ProgramDescriptor Defaults { get; } = new()
    {
        Class = WorkloadClass.Stateful,
        Stateful = true,
        Ports = [new("sql", 5432)],
    };

    public Output<string> ConnectionSecret => OutputOf<string>("connectionSecret");
}

public sealed class TestStoreDeclaration : ProgramDeclaration
{
    private ByteSize? _storage;

    public ByteSize Storage
    {
        set
        {
            Wrote();
            _storage = FabricDeclarationException.ThrowIfNullDeclarationMember(value, nameof(Storage));
        }
    }

    public StatefulWorkloadHatch WorkloadHatch
    {
        set
        {
            Wrote();
            SetHatch(value);
        }
    }

    protected override void OnDeclare(IFabricResourceDeclarationContext context)
    {
        base.OnDeclare(context);
        context.ReportStorage(_storage);
    }
}

public sealed class TestTunnel(ResourceIdentity identity) : ProgramResource(identity, Defaults)
{
    internal static ResourceTypeName Type => "Testing.TestTunnel/tunnels";
    internal static ProgramDescriptor Defaults { get; } = new()
    {
        Class = WorkloadClass.Stateless,
        Needs = new(true, "NET_ADMIN"),
    };
}

public sealed class TestTunnelDeclaration : ProgramDeclaration
{
    public UnscaledWorkloadHatch WorkloadHatch
    {
        set
        {
            Wrote();
            SetHatch(value);
        }
    }
}

public sealed class TestReferenceDeclaration : ResourceDeclaration
{
    private ProgramResource? _appliesTo;
    private TestStore? _database;

    public ProgramResource AppliesTo
    {
        set
        {
            Wrote();
            _appliesTo = Points(value, nameof(AppliesTo));
        }
    }

    public TestStore Database
    {
        set
        {
            Wrote();
            _database = Points(value, nameof(Database));
        }
    }

    public DeclarationList<INetworkEndpointResource> IngressOnlyFrom
    {
        set => FabricDeclarationException.ThrowIfInvalidList(value, nameof(IngressOnlyFrom));
    }

    protected override void OnDeclare(IFabricResourceDeclarationContext context)
    {
        if (_appliesTo is not null)
        {
            context.Subject(_appliesTo, nameof(AppliesTo));
        }
        if (_database is not null)
        {
            context.ReportComposite("program");
            context.Reference(_database);
        }
    }
}

public sealed class TestDependentResource(ResourceIdentity identity) : PhysicalResource(identity);

public sealed class TestProgramProject : IProgramProject<TestProgram>
{
    public static string Path => "TestProgram.csproj";
}

public sealed class TestTunnelProject : IProgramProject<TestTunnel>
{
    public static string Path => "TestTunnel.csproj";
}

public static class Projects
{
    private sealed class LocalAppHostProject : AppHostProject
    {
        internal LocalAppHostProject(string path) : base(path)
        {
        }
    }

    public static AppHostProject UsersAppHost { get; } = new LocalAppHostProject("Users.AppHost.csproj");
    public static AppHostProject OrdersAppHost { get; } = new LocalAppHostProject("Orders.AppHost.csproj");
    public static AppHostProject NetworkingAppHost { get; } = new LocalAppHostProject("Networking.AppHost.csproj");

    public sealed class Program : IProgramProject<TestProgram>
    {
        public static string Path => "TestProgram.csproj";
    }

    public sealed class Store : IProgramProject<TestStore>
    {
        public static string Path => "TestStore.csproj";
    }

    public sealed class Workload : IProgramProject<Providers.Workload>
    {
        public static string Path => "TestWorkload.csproj";
    }
}
