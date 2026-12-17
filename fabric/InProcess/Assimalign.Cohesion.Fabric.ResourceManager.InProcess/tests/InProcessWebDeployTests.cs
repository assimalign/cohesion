using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.Hosting;
using Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.ResourceManager.Web;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Tests;

/// <summary>
/// Verifies a Web deployment through the platform without the parent host.
/// </summary>
public sealed class InProcessWebDeployTests
{
    [Fact(DisplayName = TestResources.DisplayPrefix + "Deploy: Should serve the generated Web program and close its port on platform disposal")]
    public async Task Deploy_WebProgram_ShouldServeAndStop()
    {
        var application = TestResources.Application;
        var web = ResourceId.GetWebAppId("storefront");
        var observer = new DeploymentProbe(application, web);
        var builder = new ResourceModelBuilder(application);
        builder.Web.AddProject<Projects.Assimalign_Cohesion_Fabric_InProcess_WebFixture>("storefront", static (_, _) => { });
        builder.AddResource(context =>
        {
            context.Require(web);
            return observer;
        });

        var entry = Projects.Programs.ShouldHaveSingleItem();
        entry.Key.ShouldBe(Projects.Assimalign_Cohesion_Fabric_InProcess_WebFixture.Path);
        var started = new TaskCompletionSource<Task<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        var programs = new Dictionary<string, Func<string?, string[], Task<int>>>
        {
            [entry.Key] = (tier, args) =>
            {
                Interlocked.Increment(ref starts);
                var execution = entry.Value(tier, args);
                started.TrySetResult(execution);
                return execution;
            },
        };
        await using var platform = new InProcessPlatform(programs, AppContext.BaseDirectory);
        await using var manager = ResourceManagerApplication.CreateBuilder()
            .UseTenant(application.Tenant.Name)
            .AddPlatform(platform)
            .AddProvider(new WebResourceProvider())
            .AddProvider(observer)
            .Build();

        var deployment = (await manager.DeployAsync(builder.Build())).Value.ShouldBeOfType<ResourceDeployResult>();
        deployment.Diagnostics.ShouldBeEmpty();
        deployment.Revision.ShouldBe(1);
        var url = observer.Url;
        url.ShouldNotBeNull();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var response = await http.GetAsync(url);
        response.IsSuccessStatusCode.ShouldBeTrue();
        var program = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        program.IsCompleted.ShouldBeFalse();

        await platform.DisposeAsync();

        program.IsCompletedSuccessfully.ShouldBeTrue();
        (await program).ShouldBe(0);
        Volatile.Read(ref starts).ShouldBe(1);
        var endpoint = new Uri(url);
        using var tcp = new TcpClient();
        await Should.ThrowAsync<SocketException>(() => tcp.ConnectAsync(endpoint.Host, endpoint.Port).WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
