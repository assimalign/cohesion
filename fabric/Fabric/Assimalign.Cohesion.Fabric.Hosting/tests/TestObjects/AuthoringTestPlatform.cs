using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects;

public sealed class TestClusterSection(IFabricApplicationBuilder app)
    : PlatformSection(app, AuthoringTestPlatform.Cluster, runsPrivileged: true);

public static class AuthoringTestPlatform
{
    internal static Platform Cluster { get; } = Platform.Define("testcluster", "TestCluster");

    extension(Platforms)
    {
        public static Platform TestCluster => Cluster;
    }

    extension(IFabricApplicationBuilder app)
    {
        public TestClusterSection TestCluster => new(app);
    }
}

internal sealed class TestClusterBlock : IPlatformBlock
{
    internal Output<string>? StaticAddress { get; init; }

    public void Declare(IResourceDeclarationContext context, BlockSite site)
        => context.ReferenceFromBlock(StaticAddress?.Source, site, nameof(StaticAddress));
}

public sealed class TestClusterOutput(string name, string source)
{
    public override string ToString() => Declared.Mark($"the TestCluster output '{name}' of '{source}'");
}
