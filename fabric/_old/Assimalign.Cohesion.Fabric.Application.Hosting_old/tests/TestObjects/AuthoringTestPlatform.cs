using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects;

public sealed class TestClusterSection(IFabricApplicationBuilder app)
    : FabricApplicationTargetSection(app, AuthoringTestPlatform.Cluster, runsPrivileged: true);

public static class AuthoringTestPlatform
{
    internal static FabricApplicationTarget Cluster { get; } = FabricApplicationTarget.Create("testcluster", "TestCluster");

    extension(Platforms)
    {
        public static FabricApplicationTarget TestCluster => Cluster;
    }

    extension(IFabricApplicationBuilder app)
    {
        public TestClusterSection TestCluster => new(app);
    }
}

internal sealed class TestClusterBlock : IFabricPlatformOptions
{
    internal Output<string>? StaticAddress { get; init; }

    public void Declare(IFabricResourceDeclarationContext context, PlatformOptionsContext site)
        => context.ReferenceFromPlatformOptions(((IFabricDeclarationReference?)StaticAddress)?.Source, site, nameof(StaticAddress));
}

public sealed class TestClusterOutput(string name, string source)
{
    public override string ToString() => DeclarationTextMarker.Mark($"the TestCluster output '{name}' of '{source}'");
}
