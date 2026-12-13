using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

[CollectionDefinition(nameof(ResourceManagerRunnerTests), DisableParallelization = true)]
public sealed class ResourceManagerRunnerCollection;

[Collection(nameof(ResourceManagerRunnerTests))]
public sealed class ResourceManagerRunnerTests
{
    private static readonly ApplicationId _application = new(new TenantId("playground"), "storefront");

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsRunner: Should start the host, deploy twice and report each revision and warning")]
    public async Task RunAsync_WithTwoSubmissions_ShouldReuseStartedHost()
    {
        var provider = new RecordingProvider(TestResource.Owners, [])
        {
            Reconcile = static _ => new ResourceReconcileResult
            {
                State = ResourceReconcileState.Ready,
                Diagnostics = [new ResourceDiagnostic(ResourceDiagnosticSeverity.Warning, "TestWarning", "Applied with a warning.")],
            },
        };
        await using var manager = Build(provider);
        var runner = manager.AsRunner();
        var model = Model();
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var previousOutput = Console.Out;
        manager.Context.State.ShouldBe(HostState.Idle);

        Console.SetOut(output);
        try
        {
            await runner.RunAsync(model);
            manager.Context.State.ShouldBe(HostState.Started);
            var shutdown = manager.Context.WaitForShutdownAsync();

            await runner.RunAsync(model);

            manager.Context.State.ShouldBe(HostState.Started);
            manager.Context.WaitForShutdownAsync().ShouldBeSameAs(shutdown);
            shutdown.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            Console.SetOut(previousOutput);
        }

        provider.Reconciled.Count.ShouldBe(2);
        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(4);
        lines[0].ShouldBe("Revision 1");
        lines[1].ShouldContain("TestWarning: Applied with a warning.");
        lines[2].ShouldBe("Revision 2");
        lines[3].ShouldContain("TestWarning: Applied with a warning.");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsRunner: Should report an error to standard error and throw")]
    public async Task RunAsync_WithErrorDiagnostic_ShouldReportAndThrow()
    {
        var provider = new RecordingProvider(TestResource.Owners, [])
        {
            Reconcile = static _ => new ResourceReconcileResult
            {
                State = ResourceReconcileState.Failed,
                Diagnostics = [new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, "TestFailure", "Apply failed.")],
            },
        };
        await using var manager = Build(provider);
        var runner = manager.AsRunner();
        var model = Model();
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var errors = new StringWriter(CultureInfo.InvariantCulture);
        var previousOutput = Console.Out;
        var previousErrors = Console.Error;

        Console.SetOut(output);
        Console.SetError(errors);
        try
        {
            await Should.ThrowAsync<InvalidOperationException>(() => runner.RunAsync(model));
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousErrors);
        }

        output.ToString().TrimEnd().ShouldBe("Revision 0");
        errors.ToString().ShouldContain("TestFailure: Apply failed.");
        manager.Context.State.ShouldBe(HostState.Started);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsRunner: Should refuse a stopped or disposed host before calling a provider")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_WithStoppedOrDisposedHost_ShouldThrowBeforeDeployment(bool disposeBeforeStart)
    {
        var log = new List<string>();
        var provider = new RecordingProvider(TestResource.Owners, log);
        await using var manager = Build(provider);
        var runner = manager.AsRunner();
        if (disposeBeforeStart)
        {
            await ((IAsyncDisposable)manager).DisposeAsync();
        }
        else
        {
            await ((IHost)manager).StartAsync();
            await ((IHost)manager).StopAsync();
        }

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => runner.RunAsync(Model()));

        exception.Message.ShouldBe("The resource manager host has stopped.");
        manager.Context.State.ShouldBe(disposeBeforeStart ? HostState.Idle : HostState.Stopped);
        log.ShouldBeEmpty();
    }

    private static ResourceManagerHost Build(RecordingProvider provider)
        => ResourceManagerBuilder.Create().UseTenant(_application.Tenant.Name).AddPlatform(new TestPlatform(provider)).Build();

    private static ResourceModel Model()
        => new ResourceModelBuilder(_application).AddResource(new TestResource("resource")).Build();
}
