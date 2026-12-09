using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Application.Hosting;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess;
using Assimalign.Cohesion.Fabric.ResourceManager.Web;
using Assimalign.Cohesion.Fabric.Web;

using AppHostApplication = Assimalign.Cohesion.Fabric.Application.Hosting.Application;

namespace Assimalign.Cohesion.Fabric.InProcess.AppHostFixture;

internal static class Program
{
    private static readonly TenantName _tenant = "local";

    internal static Task<int> Main() => RunAsync();

    internal static async Task<int> RunAsync(
        CancellationToken cancellationToken = default,
        Func<Func<string?, string[], Task<int>>, Func<string?, string[], Task<int>>>? decorate = null,
        Action<InProcessHost, AppHostApplication>? applicationBuilt = null)
    {
        try
        {
            var programs = decorate is null
                ? Projects.Programs
                : Projects.Programs.ToDictionary(static entry => entry.Key, entry => decorate(entry.Value), StringComparer.Ordinal);
            await using var local = InProcessHost.Create(_tenant, programs,
                manager => manager.AddProvider(new WebResourceProvider()).AddResourceType<WebResource>());
            await using var app = BuildApplication(local.Runner);
            applicationBuilt?.Invoke(local, app);
            await app.RunAsync(cancellationToken);
            return 0;
        }
        catch (InvalidOperationException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    internal static string WebProjectPath => Projects.Assimalign_Cohesion_Fabric_InProcess_WebFixture.Path;

    internal static AppHostApplication BuildImageApplication(IApplicationRunner runner, ProgramImages? images = null)
        => BuildApplication(Projects.WithImages(runner, images));

    private static AppHostApplication BuildApplication(IApplicationRunner runner)
    {
        var builder = ApplicationBuilder.Create(_tenant, "storefront", runner);
        builder.Web.AddProject<Projects.Assimalign_Cohesion_Fabric_InProcess_WebFixture>("storefront", static (_, _) => { });
        return builder.Build();
    }
}
