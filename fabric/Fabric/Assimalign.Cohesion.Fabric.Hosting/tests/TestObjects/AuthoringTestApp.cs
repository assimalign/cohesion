using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects;

internal static class AuthoringTestApp
{
    internal static FabricApplicationBuilder CreateApp(string name = "reports")
        => FabricApplication.CreateBuilder(name, Platforms.InProcess, Platforms.TestCluster);

    internal static FabricApplicationBuilder CreateLocalApp()
        => FabricApplication.CreateBuilder("reports", Platforms.InProcess);

    internal static TestProgram AddProgram(FabricApplicationBuilder app, string name = "api")
        => app.TestPrograms.Add<Projects.Program>(name);

    internal static Gateway AddGateway(FabricApplicationBuilder app)
        => app.Networking.AddGateway("edge", new() { Listeners = new() { ["https"] = new() { Port = 443 } } });

}
