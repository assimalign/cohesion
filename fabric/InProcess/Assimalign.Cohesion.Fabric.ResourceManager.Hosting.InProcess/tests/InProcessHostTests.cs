using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.InProcess.AppHostFixture;
using Assimalign.Cohesion.Fabric.ResourceManager.Client;
using Assimalign.Cohesion.Fabric.Serialization;
using Assimalign.Cohesion.Hosting;

using AppHostApplication = Assimalign.Cohesion.Fabric.Application.Hosting.Application;

using Shouldly;
using Xunit;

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
        var built = new TaskCompletionSource<(InProcessHost Host, AppHostApplication App)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Console.SetOut(output);
        var run = Program.RunAsync(shutdown.Token,
            entry => (tier, args) =>
            {
                var execution = ObserveEntryAsync(entry, tier, args);
                entryStarted.TrySetResult(execution);
                return execution;
            },
            (host, app) => built.SetResult((host, app)));
        try
        {
            var (host, app) = await built.Task.WaitAsync(_timeout);
            await WaitForStartAsync(app, run);
            host.Context.State.ShouldBe(HostState.Started);
            host.ResourceManager.Context.State.ShouldBe(HostState.Started);

            var execution = await entryStarted.Task.WaitAsync(_timeout);
            var workload = new ResourceAddress(app.Context.Model.Scope, ResourceId.GetWorkloadId("storefront"));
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

            if (cancelRun)
            {
                await shutdown.CancelAsync();
            }
            else
            {
                await ((IHost)app).StopAsync().WaitAsync(_timeout);
            }

            await webStopped.Task.WaitAsync(_timeout);
            host.ResourceManager.Context.State.ShouldBe(HostState.Stopped);
            host.Context.State.ShouldBe(HostState.Stopping);
            execution.IsCompleted.ShouldBeFalse();
            run.IsCompleted.ShouldBeFalse();
            allowEntryToReturn.TrySetResult();

            (await run.WaitAsync(_timeout)).ShouldBe(0);
            host.Context.State.ShouldBe(HostState.Stopped);
            execution.IsCompletedSuccessfully.ShouldBeTrue();
            (await execution).ShouldBe(0);
            using var tcp = new TcpClient();
            await Should.ThrowAsync<SocketException>(() => tcp.ConnectAsync(url.Host, url.Port).WaitAsync(_timeout));
            var stopped = await Should.ThrowAsync<InvalidOperationException>(() => host.Runner.RunAsync(app.Context.Model));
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
        var built = new TaskCompletionSource<(InProcessHost Host, AppHostApplication App)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var shutdown = new CancellationTokenSource(_timeout);
        Console.SetError(errors);
        try
        {
            var run = Program.RunAsync(shutdown.Token,
                _ => static (_, _) => throw new InvalidOperationException("fixture entry failed"),
                (host, app) => built.SetResult((host, app)));
            (await run.WaitAsync(_timeout)).ShouldBe(1);
            var (host, app) = await built.Task.WaitAsync(_timeout);
            app.Context.State.ShouldBe(HostState.Failed);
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

    [Fact(DisplayName = displayPrefix + "Runner: Should omit the URL for a removed workload while it drains")]
    public async Task RunAsync_RemovedWorkload_ShouldStopReportingTheUrl()
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var previousOutput = Console.Out;
        var built = new TaskCompletionSource<(InProcessHost Host, AppHostApplication App)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowEntryToReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var shutdown = new CancellationTokenSource();
        Console.SetOut(output);
        var run = Program.RunAsync(shutdown.Token, entry => async (tier, args) =>
        {
            int exitCode = await entry(tier, args);
            await allowEntryToReturn.Task;
            return exitCode;
        }, (host, app) => built.SetResult((host, app)));
        try
        {
            var (host, app) = await built.Task.WaitAsync(_timeout);
            await WaitForStartAsync(app, run);
            output.ToString().ShouldContain(" url ");
            output.GetStringBuilder().Clear();

            await host.Runner.RunAsync(new ResourceModel(app.Context.Model.Scope, [])).WaitAsync(_timeout);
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

    [Fact(DisplayName = displayPrefix + "HTTP runner: Should deploy the fixture AppHost and serve the fixture program")]
    public async Task StartAsync_HttpRunner_ShouldDeployAndServeProgram()
    {
        var programAddress = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var local = Program.CreateHttpHost(address => programAddress.TrySetResult(address));
        await ((IHost)local).StartAsync().WaitAsync(_timeout);
        var endpoint = local.ResourceManager.HttpEndpoint.ShouldNotBeNull();
        using var client = ResourceManagerClient.Create(new UriBuilder("http", endpoint.Address.ToString(), endpoint.Port).Uri, local.ResourceManager.Context.Tenant);
        await using var app = Program.BuildApplication(client.AsRunner());

        await ((IHost)app).StartAsync().WaitAsync(_timeout);
        app.Context.Model.Scope.IsApplication(out var application).ShouldBeTrue();
        (await client.GetApplicationAsync(application)).Revision.ShouldBe(1);
        var web = await programAddress.Task.WaitAsync(_timeout);
        using var http = new HttpClient { Timeout = _timeout };
        using var response = await http.GetAsync(web);
        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
    }

    private static async Task WaitForStartAsync(AppHostApplication app, Task run)
    {
        using var timeout = new CancellationTokenSource(_timeout);
        while (app.Context.State != HostState.Started)
        {
            if (run.IsCompleted)
            {
                await run;
                throw new InvalidOperationException("The AppHost run ended before it started.");
            }
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }
    }
}
