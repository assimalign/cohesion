using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Fabric.Networking.ResourceProvider.Tests.TestObjects;

public static class AuthoringTestPlatform
{
    internal static FabricApplicationTarget Local { get; } = FabricApplicationTarget.Create("testlocal", "TestLocal");
    internal static FabricApplicationTarget Scoped { get; } = FabricApplicationTarget.Create("testnetwork", "TestNetwork");

    extension(Platforms)
    {
        public static FabricApplicationTarget TestNetwork => Scoped;
    }

    extension(IFabricApplicationBuilder app)
    {
        public TestNetworkSection TestNetwork => new(app);
    }
}

public sealed class TestNetworkSection(IFabricApplicationBuilder app)
    : FabricApplicationTargetSection(app, AuthoringTestPlatform.Scoped, runsPrivileged: false)
{
    public TestNetworkPolicy AddNetworkPolicy(string name, TestNetworkPolicyDeclaration declaration)
        => new(Declare("Testing.Network/policies", name, declaration));
}

public sealed class TestNetworkPolicy(ResourceIdentity identity) : Resource(identity);

public sealed class TestNetworkPolicyDeclaration : ResourceDeclaration
{
    private ProgramResource? _subject;

    public required ProgramResource AppliesTo { set => _subject = Points(value, nameof(AppliesTo)); }

    protected override void OnDeclare(IFabricResourceDeclarationContext context)
        => context.Subject(_subject!, nameof(AppliesTo));
}
