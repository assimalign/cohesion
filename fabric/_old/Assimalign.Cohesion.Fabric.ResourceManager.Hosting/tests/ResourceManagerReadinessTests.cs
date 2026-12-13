using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

public sealed class ResourceManagerReadinessTests
{
    private static readonly ApplicationId _application = new(new TenantId("playground"), "storefront");
    private static readonly ResourceDiagnostic _warning = new(ResourceDiagnosticSeverity.Warning, "TestWarning", "Warning from the provider.");

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should wait for ready outputs and report a warning once")]
    public async Task DeployAsync_WithPendingResource_ShouldRetryAndPublishOnlyReadyOutputs()
    {
        var clock = new ReadinessTimeProvider();
        var first = new TestResource("first");
        var second = new TestResource("second");
        second.Bind(new ResourceBinding(first));
        var polls = 0;
        var provider = new RecordingProvider(TestResource.Owners, [])
        {
            Reconcile = context => context.Resource == first && ++polls < 3
                ? new ResourceReconcileResult
                {
                    State = ResourceReconcileState.Pending,
                    Diagnostics = [_warning],
                    Outputs = new Dictionary<string, string> { ["intermediate"] = "pending" },
                }
                : new ResourceReconcileResult
                {
                    State = ResourceReconcileState.Ready,
                    Diagnostics = context.Resource == first ? [_warning] : [],
                    Outputs = new Dictionary<string, string> { ["value"] = "ready" },
                },
        };
        await using var manager = Build(clock, provider);

        var deployment = manager.DeployAsync(Model(first, second)).AsTask();
        foreach (var milliseconds in new[] { 25, 50 })
        {
            (await clock.AdvanceToNextTimerAsync()).ShouldBe(TimeSpan.FromMilliseconds(milliseconds));
        }
        var result = await deployment;

        result.Revision.ShouldBe(1);
        result.Diagnostics.ShouldHaveSingleItem().ShouldBe(_warning with { Resource = first.Id });
        polls.ShouldBe(3);
        provider.Reconciled.Count.ShouldBe(4);
        foreach (var attempt in provider.Reconciled.Take(3))
        {
            attempt.ShouldBeSameAs(provider.Reconciled[0]);
        }
        var dependent = provider.Reconciled[3];
        dependent.Resource.ShouldBeSameAs(second);
        var output = dependent.Outputs.ShouldHaveSingleItem();
        output.Key.ShouldBe(new ResourceOutputReference(_application.Tenant.Name, _application.Name, first.Id, "value"));
        output.Value.ShouldBe("ready");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should back off to the deadline and preserve the deployed state")]
    public async Task DeployAsync_WithPendingUntilTimeout_ShouldKeepRevisionAndStopApplying()
    {
        var clock = new ReadinessTimeProvider();
        var original = new TestResource("first");
        var changed = new TestResource("first");
        var next = new TestResource("next");
        next.Bind(new ResourceBinding(changed));
        var timeout = TimeSpan.FromMilliseconds(3000);
        var polls = 0;
        var provider = new RecordingProvider(TestResource.Owners, [])
        {
            Reconcile = context => context.Resource == changed
                ? new ResourceReconcileResult
                {
                    State = ResourceReconcileState.Pending,
                    Diagnostics = [_warning with { Message = $"Pending observation {++polls}" }],
                }
                : new ResourceReconcileResult { State = ResourceReconcileState.Ready },
        };
        await using var manager = Build(clock, provider, timeout);
        var previous = await manager.DeployAsync(Model(original));

        var deployment = manager.DeployAsync(Model(changed, next)).AsTask();
        foreach (var milliseconds in new[] { 25, 50, 100, 200, 400, 800, 1000, 425 })
        {
            (await clock.AdvanceToNextTimerAsync()).ShouldBe(TimeSpan.FromMilliseconds(milliseconds));
        }
        var result = await deployment.WaitAsync(TimeSpan.FromSeconds(5));

        result.Revision.ShouldBe(previous.Revision);
        polls.ShouldBe(9);
        provider.Reconciled.ShouldNotContain(context => context.Resource == next);
        (await manager.GetResourceAsync(new ResourceAddress(_application, original.Id))).Resource.ShouldBeSameAs(original);
        result.Diagnostics.Count.ShouldBe(2);
        result.Diagnostics[0].ShouldBe(_warning with { Resource = changed.Id, Message = "Pending observation 9" });
        var error = result.Diagnostics[1];
        error.Severity.ShouldBe(ResourceDiagnosticSeverity.Error);
        error.Code.ShouldBe("ReconcileTimedOut");
        error.Resource.ShouldBe(changed.Id);
        error.Message.ShouldContain(changed.Id.ToString());
        error.Message.ShouldContain(timeout.ToString());
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should accept a ready result at the readiness deadline")]
    public async Task DeployAsync_WhenReadyAtDeadline_ShouldSucceed()
    {
        var clock = new ReadinessTimeProvider();
        var started = clock.GetTimestamp();
        var timeout = TimeSpan.FromMilliseconds(30);
        var provider = new RecordingProvider(TestResource.Owners, [])
        {
            Reconcile = _ => new ResourceReconcileResult
            {
                State = clock.GetElapsedTime(started) == timeout ? ResourceReconcileState.Ready : ResourceReconcileState.Pending,
            },
        };
        await using var manager = Build(clock, provider, timeout);

        var deployment = manager.DeployAsync(Model(new TestResource("resource"))).AsTask();
        (await clock.AdvanceToNextTimerAsync()).ShouldBe(TimeSpan.FromMilliseconds(25));
        (await clock.AdvanceToNextTimerAsync()).ShouldBe(TimeSpan.FromMilliseconds(5));
        var result = await deployment.WaitAsync(TimeSpan.FromSeconds(5));

        provider.Reconciled.Count.ShouldBe(3);
        result.Diagnostics.ShouldBeEmpty();
        result.Revision.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should return only the final failure diagnostics")]
    public async Task DeployAsync_WithPendingThenFailed_ShouldUseFinalDiagnostics()
    {
        var clock = new ReadinessTimeProvider();
        var first = new TestResource("first");
        var next = new TestResource("next");
        next.Bind(new ResourceBinding(first));
        var failure = new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, "TestFailure", "The provider failed.");
        var polls = 0;
        var provider = new RecordingProvider(TestResource.Owners, [])
        {
            Reconcile = _ => ++polls == 1
                ? new ResourceReconcileResult { State = ResourceReconcileState.Pending, Diagnostics = [_warning] }
                : new ResourceReconcileResult { State = ResourceReconcileState.Failed, Diagnostics = [failure] },
        };
        await using var manager = Build(clock, provider);

        var deployment = manager.DeployAsync(Model(first, next)).AsTask();
        await clock.AdvanceToNextTimerAsync();
        var result = await deployment;

        result.Revision.ShouldBe(0);
        result.Diagnostics.ShouldHaveSingleItem().ShouldBe(failure with { Resource = first.Id });
        polls.ShouldBe(2);
        provider.Reconciled.ShouldNotContain(context => context.Resource == next);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should wait for a pending plan child before applying its owner")]
    public async Task DeployAsync_WithPendingChild_ShouldWaitBeforeOwner()
    {
        var clock = new ReadinessTimeProvider();
        var child = new TestResource("child", TestResource.Children);
        var owner = new TestResource("owner");
        var log = new List<string>();
        var ownerProvider = new RecordingProvider(TestResource.Owners, log) { Plan = _ => new ResourcePlan { Children = [child] } };
        var polls = 0;
        var childProvider = new RecordingProvider(TestResource.Children, log)
        {
            Reconcile = _ => new ResourceReconcileResult
            {
                State = ++polls == 1 ? ResourceReconcileState.Pending : ResourceReconcileState.Ready,
                Outputs = new Dictionary<string, string> { ["value"] = polls.ToString(CultureInfo.InvariantCulture) },
            },
        };
        await using var manager = ResourceManagerBuilder.Create(clock).UseTenant(_application.Tenant.Name)
            .AddPlatform(new TestPlatform(ownerProvider, childProvider)).Build();

        var deployment = manager.DeployAsync(Model(owner)).AsTask();
        await clock.AdvanceToNextTimerAsync();
        var result = await deployment;

        result.Revision.ShouldBe(1);
        result.Diagnostics.ShouldBeEmpty();
        log.ShouldBe(["plan owner", "plan child", "reconcile child", "reconcile child", "reconcile owner"]);
        ownerProvider.Reconciled.ShouldHaveSingleItem().Outputs.ShouldHaveSingleItem().Value.ShouldBe("2");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should observe cancellation during a readiness delay")]
    public async Task DeployAsync_WhenReadinessWaitIsCancelled_ShouldStopPolling()
    {
        var clock = new ReadinessTimeProvider();
        var first = new TestResource("first");
        var next = new TestResource("next");
        next.Bind(new ResourceBinding(first));
        var provider = new RecordingProvider(TestResource.Owners, [])
        {
            Reconcile = static _ => new ResourceReconcileResult { State = ResourceReconcileState.Pending },
        };
        await using var manager = Build(clock, provider);
        using var cancellation = new CancellationTokenSource();

        var deployment = manager.DeployAsync(Model(first, next), cancellation.Token).AsTask();
        await clock.NextTimerAsync();
        await cancellation.CancelAsync();

        var exception = await Should.ThrowAsync<OperationCanceledException>(
            () => deployment.WaitAsync(TimeSpan.FromSeconds(5)));
        exception.CancellationToken.ShouldBe(cancellation.Token);
        provider.Reconciled.ShouldHaveSingleItem().Resource.ShouldBeSameAs(first);
        await Should.ThrowAsync<KeyNotFoundException>(async () =>
            await manager.GetResourceAsync(new ResourceAddress(_application, first.Id)));
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - UseReadinessTimeout: Should refuse a nonpositive timeout")]
    [InlineData(0)]
    [InlineData(-1)]
    public void UseReadinessTimeout_WithNonpositiveTimeout_ShouldThrow(int milliseconds)
    {
        var builder = ResourceManagerBuilder.Create();

        Should.Throw<ArgumentOutOfRangeException>(() => builder.UseReadinessTimeout(TimeSpan.FromMilliseconds(milliseconds)))
            .ParamName.ShouldBe("timeout");
    }

    private static ResourceManagerHost Build(ReadinessTimeProvider clock, RecordingProvider provider, TimeSpan? timeout = null)
    {
        var builder = ResourceManagerBuilder.Create(clock).UseTenant(_application.Tenant.Name)
            .AddPlatform(new TestPlatform(provider));
        if (timeout is { } limit)
        {
            builder.UseReadinessTimeout(limit);
        }
        return builder.Build();
    }

    private static ResourceModel Model(params Resource[] resources)
    {
        var builder = new ResourceModelBuilder(_application);
        foreach (var resource in resources)
        {
            builder.AddResource(resource);
        }
        return builder.Build();
    }
}
