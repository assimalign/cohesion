using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Workloads.ResourceProvider.Tests.TestObjects;

internal static class AuthoringTestPlatform
{
    internal static FabricApplicationTarget Local { get; } = FabricApplicationTarget.Define("testlocal", "TestLocal");
}
