using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Networking.Tests.TestObjects;

public static class AuthoringTestPlatform
{
    internal static Platform Local { get; } = Platform.Define("testlocal", "TestLocal");
    internal static Platform Scoped { get; } = Platform.Define("testnetwork", "TestNetwork");

    extension(Platforms)
    {
        public static Platform TestNetwork => Scoped;
    }

    extension(IFabricApplicationBuilder app)
    {
        public TestNetworkSection TestNetwork => new(app);
    }
}

public sealed class TestNetworkSection(IFabricApplicationBuilder app)
    : PlatformSection(app, AuthoringTestPlatform.Scoped, runsPrivileged: false)
{
    public TestNetworkPolicy AddNetworkPolicy(string name, TestNetworkPolicyDeclaration declaration)
        => new(Declare("Testing.Network/policies", name, declaration));
}

public sealed class TestNetworkPolicy(ResourceIdentity identity) : Resource(identity);

public sealed class TestNetworkPolicyDeclaration : ResourceDeclaration
{
    private ProgramResource? _subject;

    public required ProgramResource AppliesTo { set => _subject = Points(value, nameof(AppliesTo)); }

    protected override void OnDeclare(IResourceDeclarationContext context)
        => context.Subject(_subject!, nameof(AppliesTo));
}
