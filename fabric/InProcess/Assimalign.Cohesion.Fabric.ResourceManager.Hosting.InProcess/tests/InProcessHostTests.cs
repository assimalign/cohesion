using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.InProcess.AppHostFixture;
using Assimalign.Cohesion.Fabric.Serialization;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess.Tests;

/// <summary>
/// Exercises the runnable AppHost composition with the Web program's generated bridge.
/// </summary>
[Collection("AppHost")]
public sealed class InProcessHostTests
{
    private const string displayPrefix = "Cohesion Test [Fabric.ResourceManager.Hosting.InProcess] - ";
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(20);

    [Theory(DisplayName = displayPrefix + "AppHost: Should serve the deployed URL and join the program when the host run stops")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_WebProgram_ShouldServeAndDrain(bool cancelRun)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var previousOutput = Console.Out;
        var entryStarted = new TaskCompletionSource<Task<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var webStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowEntryToReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var shutdown = new CancellationTokenSource();
        var built = new TaskCompletionSource<(InProcessHost Host, ResourceModel Model, Task<ResourceManagerResult<ResourceDeployResult>> Deployment)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Console.SetOut(output);
        var run = Program.RunAsync(shutdown.Token,
            entry => (tier, args) =>
            {
                var execution = ObserveEntryAsync(entry, tier, args);
                entryStarted.TrySetResult(execution);
                return execution;
            },
            (host, model, task) => built.SetResult((host, model, task)));
        try
        {
            var (host, model, deployment) = await built.Task.WaitAsync(_timeout);
            (await deployment.WaitAsync(_timeout)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(1);
            host.Context.State.ShouldBe(HostState.Started);
            host.ResourceManager.Context.State.ShouldBe(HostState.Started);

            var execution = await entryStarted.Task.WaitAsync(_timeout);
            var workload = new ResourceAddress(model.Scope, ResourceId.GetWorkloadId("storefront"));
            string prefix = $"{workload} url ";
            string line = output.ToString().Split(Environment.NewLine)
                .Single(value => value.Contains(" url ", StringComparison.Ordinal));
            line.ShouldStartWith(prefix);
            var url = new Uri(line[prefix.Length..]);
            output.ToString().ShouldContain("Revision 1");

            using var http = new HttpClient { Timeout = _timeout };
            using var response = await http.GetAsync(url);
            response.IsSuccessStatusCode.ShouldBeTrue();
            execution.IsCompleted.ShouldBeFalse();

            Task stop = Task.CompletedTask;
            if (cancelRun)
            {
                await shutdown.CancelAsync();
            }
            else
            {
                stop = ((IHost)host).StopAsync();
            }

            await webStopped.Task.WaitAsync(_timeout);
            host.ResourceManager.Context.State.ShouldBe(HostState.Stopped);
            host.Context.State.ShouldBe(HostState.Stopping);
            execution.IsCompleted.ShouldBeFalse();
            run.IsCompleted.ShouldBeFalse();
            allowEntryToReturn.TrySetResult();

            await stop.WaitAsync(_timeout);
            (await run.WaitAsync(_timeout)).ShouldBe(0);
            host.Context.State.ShouldBe(HostState.Stopped);
            execution.IsCompletedSuccessfully.ShouldBeTrue();
            (await execution).ShouldBe(0);
            using var tcp = new TcpClient();
            await Should.ThrowAsync<SocketException>(() => tcp.ConnectAsync(url.Host, url.Port).WaitAsync(_timeout));
            var stopped = await Should.ThrowAsync<InvalidOperationException>(() => host.DeployAsync(model));
            stopped.Message.ShouldContain("host has stopped");
        }
        finally
        {
            allowEntryToReturn.TrySetResult();
            await shutdown.CancelAsync();
            try
            {
                await run.WaitAsync(_timeout);
            }
            finally
            {
                Console.SetOut(previousOutput);
            }
        }

        async Task<int> ObserveEntryAsync(Func<string?, string[], Task<int>> entry, string? tier, string[] args)
        {
            int code = await entry(tier, args);
            webStopped.TrySetResult();
            await allowEntryToReturn.Task;
            return code;
        }
    }

    [Fact(DisplayName = displayPrefix + "AppHost: Should fail startup and return 1 when an entry throws")]
    public async Task RunAsync_EntryThrows_ShouldPrintDiagnosticAndFail()
    {
        using var errors = new StringWriter(CultureInfo.InvariantCulture);
        var previousErrors = Console.Error;
        var built = new TaskCompletionSource<(InProcessHost Host, ResourceModel Model, Task<ResourceManagerResult<ResourceDeployResult>> Deployment)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var shutdown = new CancellationTokenSource(_timeout);
        Console.SetError(errors);
        try
        {
            var run = Program.RunAsync(shutdown.Token,
                _ => static (_, _) => throw new InvalidOperationException("fixture entry failed"),
                (host, model, task) => built.SetResult((host, model, task)));
            (await run.WaitAsync(_timeout)).ShouldBe(1);
            var (host, model, deployment) = await built.Task.WaitAsync(_timeout);
            (await deployment).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("reconcileFailed");
            host.Context.State.ShouldBe(HostState.Stopped);
            host.ResourceManager.Context.State.ShouldBe(HostState.Stopped);
            errors.ToString().ShouldContain("ProgramThrew");
            errors.ToString().ShouldContain("fixture entry failed");
            errors.ToString().ShouldContain("The deployment reported an error.");
        }
        finally
        {
            Console.SetError(previousErrors);
        }
    }

    [Fact(DisplayName = displayPrefix + "DeployAsync: Should omit the URL for a removed workload while it drains")]
    public async Task RunAsync_RemovedWorkload_ShouldStopReportingTheUrl()
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var previousOutput = Console.Out;
        var built = new TaskCompletionSource<(InProcessHost Host, ResourceModel Model, Task<ResourceManagerResult<ResourceDeployResult>> Deployment)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowEntryToReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var shutdown = new CancellationTokenSource();
        Console.SetOut(output);
        var run = Program.RunAsync(shutdown.Token, entry => async (tier, args) =>
        {
            int exitCode = await entry(tier, args);
            await allowEntryToReturn.Task;
            return exitCode;
        }, (host, model, task) => built.SetResult((host, model, task)));
        try
        {
            var (host, model, deployment) = await built.Task.WaitAsync(_timeout);
            (await deployment.WaitAsync(_timeout)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(1);
            output.ToString().ShouldContain(" url ");
            output.GetStringBuilder().Clear();

            await host.DeployAsync(new ResourceModel(model.Scope, [])).WaitAsync(_timeout);
            output.ToString().ShouldContain("Revision 2");
            output.ToString().ShouldContain("ReleaseIncomplete");
            output.ToString().ShouldNotContain(" url ");
        }
        finally
        {
            allowEntryToReturn.TrySetResult();
            await shutdown.CancelAsync();
            try
            {
                await run.WaitAsync(_timeout);
            }
            finally
            {
                Console.SetOut(previousOutput);
            }
        }
    }

    [Fact(DisplayName = displayPrefix + "HTTP deployment: Should deploy the fixture AppHost and serve the fixture program")]
    public async Task StartAsync_HttpDeployment_ShouldDeployAndServeProgram()
    {
        var programAddress = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var local = Program.CreateHttpHost(address => programAddress.TrySetResult(address));
        await ((IHost)local).StartAsync().WaitAsync(_timeout);
        var endpoint = local.ResourceManager.HttpEndpoint.ShouldNotBeNull();
        using var client = new HttpClient { BaseAddress = new UriBuilder("http", endpoint.Address.ToString(), endpoint.Port).Uri, Timeout = _timeout };
        var model = Program.BuildModel();
        model.Scope.IsApplication(out var application).ShouldBeTrue();
        using var stream = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceModelAsync(stream, model);
        using var body = new ByteArrayContent(stream.ToArray());
        using var deployed = await client.PostAsync(application.Value, body);
        deployed.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        using var scope = JsonDocument.Parse(await client.GetStringAsync(application.Value));
        scope.RootElement.GetProperty("revision").GetInt64().ShouldBe(1);
        var web = await programAddress.Task.WaitAsync(_timeout);
        using var http = new HttpClient { Timeout = _timeout };
        using var response = await http.GetAsync(web);
        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
    }
}
