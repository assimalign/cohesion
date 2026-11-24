using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Fabric.Tests.TestObjects;

internal static class AuthoringTestApp
{
    internal static CohesionApplicationBuilder CreateApp(string name = "reports")
        => CohesionApplication.CreateBuilder(name, Platforms.InProcess, Platforms.TestCluster);

    internal static CohesionApplicationBuilder CreateLocalApp()
        => CohesionApplication.CreateBuilder("reports", Platforms.InProcess);

    internal static TestProgram AddProgram(CohesionApplicationBuilder app, string name = "api")
        => app.TestPrograms.Add<Projects.Program>(name);

    internal static Gateway AddGateway(CohesionApplicationBuilder app)
        => app.Networking.AddGateway("edge", new() { Listeners = new() { ["https"] = new() { Port = 443 } } });

    internal static async Task<CohesionApplicationBuilder> RunAppAsync()
    {
        var app = CreateApp();
        await app.RunAsync(["emit"]);
        return app;
    }
}
