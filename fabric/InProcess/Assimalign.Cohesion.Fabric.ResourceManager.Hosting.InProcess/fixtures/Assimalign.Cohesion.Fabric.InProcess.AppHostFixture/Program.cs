using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess;
using Assimalign.Cohesion.Fabric.ResourceManager.Web;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.InProcess.AppHostFixture;

internal static class Program
{
    private static readonly TenantName _tenant = "local";

    internal static Task<int> Main() => RunAsync();

    internal static async Task<int> RunAsync(
        CancellationToken cancellationToken = default,
        Func<Func<string?, string[], Task<int>>, Func<string?, string[], Task<int>>>? decorate = null,
        Action<InProcessHost, ResourceModel, Task<ResourceManagerResult<ResourceDeployResult>>>? deploymentStarted = null)
    {
        try
        {
            var programs = decorate is null
                ? Projects.Programs
                : Projects.Programs.ToDictionary(static entry => entry.Key, entry => decorate(entry.Value), StringComparer.Ordinal);
            await using var local = InProcessHost.Create(_tenant, programs,
                manager => manager.AddProvider(new WebResourceProvider()));
            var model = BuildModel();
            var deployment = local.DeployAsync(model, cancellationToken: cancellationToken);
            deploymentStarted?.Invoke(local, model, deployment);
            if (await deployment is ResourceManagerError error)
            {
                Console.Error.WriteLine(error.Message);
                Console.Error.WriteLine("The deployment reported an error.");
                return 1;
            }
            try
            {
                await local.Context.WaitForShutdownAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller ended the run. Disposal drains the programs.
            }
            return 0;
        }
        catch (InvalidOperationException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    internal static string WebProjectPath => Projects.Assimalign_Cohesion_Fabric_InProcess_WebFixture.Path;

    internal static async Task DeployImagesAsync(ResourceModel model, ProgramImages images, Func<ResourceModel, Task> deploy,
        CancellationToken cancellationToken = default)
    {
        var options = images with { ProjectFile = images.ProjectFile ?? FixtureProject() };
        await deploy(await options.ApplyAsync(model, cancellationToken));

        static string FixtureProject([CallerFilePath] string source = "")
            => Path.Combine(Path.GetDirectoryName(source)!, "Assimalign.Cohesion.Fabric.InProcess.AppHostFixture.csproj");
    }

    internal static InProcessHost CreateHttpHost(Action<Uri> onProgramEndpoint)
    {
        var programs = Projects.Programs.ToDictionary(static entry => entry.Key, entry => Observe(entry.Value), StringComparer.Ordinal);
        return InProcessHost.Create(_tenant, programs, manager => manager
            .AddProvider(new WebResourceProvider())
            .UseHttp(new IPEndPoint(IPAddress.Loopback, 0)));

        Func<string?, string[], Task<int>> Observe(Func<string?, string[], Task<int>> entry) => (tier, args) =>
        {
            if (AppEnvironment.TryGetEndpoint("http", out var address))
            {
                onProgramEndpoint(address);
            }
            return entry(tier, args);
        };
    }

    internal static ResourceModel BuildModel()
    {
        var builder = new ResourceModelBuilder(new ApplicationId(new TenantId(_tenant), "storefront"));
        builder.Web.AddProject<Projects.Assimalign_Cohesion_Fabric_InProcess_WebFixture>("storefront", static (_, _) => { });
        return builder.Build();
    }
}
