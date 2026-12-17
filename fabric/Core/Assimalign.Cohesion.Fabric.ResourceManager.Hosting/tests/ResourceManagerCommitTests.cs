using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.ResourceManager.Store;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

/// <summary>
/// Verifies the boundary between compensating new resources and releasing committed removals.
/// </summary>
public sealed class ResourceManagerCommitTests
{
    private const string Prefix = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should ";
    private static readonly TenantId _tenant = new("contoso");

    [Theory(DisplayName = Prefix + "preserve every removed resource until the replacement commits")]
    [InlineData("conflict")]
    [InlineData("io")]
    [InlineData("cancel")]
    public async Task DeployAsync_WithUncommittedRemovals_ShouldReleaseOnlyNewResources(string failure)
    {
        using var cancellation = new CancellationTokenSource();
        var log = new List<string>();
        var store = new RejectingStore();
        var child = new TestResource("child", TestResource.Children);
        var owner = new TestResource("owner");
        var other = new TestResource("other");
        var added = new TestResource("added");
        var provider = new RecordingProvider(TestResource.Owners, log)
        {
            Plan = resource => new ProviderResourcePlan { Children = resource.Id == owner.Id ? [child] : [] },
            Reconcile = operation =>
            {
                if (failure == "cancel" && operation.Resource.Id == added.Id)
                {
                    cancellation.Cancel();
                }
                return new ProviderResourceReconcileResult { State = ProviderResourceReconcileState.Ready };
            }
        };
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name).UseStore(store)
            .AddPlatform(new TestPlatform(provider, new RecordingProvider(TestResource.Children, log))).Build();
        (await manager.DeployAsync(Model(owner, other))).Value.ShouldBeOfType<ResourceDeployResult>();
        var before = (await store.GetAsync(_tenant)).ShouldNotBeNull();
        store.RejectCommit = failure == "conflict";
        store.FailCommit = failure == "io";
        log.Clear();

        var replacement = manager.DeployAsync(Model(added), 1, cancellation.Token).AsTask();

        if (failure == "cancel")
        {
            var exception = await Should.ThrowAsync<OperationCanceledException>(() => replacement);
            exception.CancellationToken.ShouldBe(cancellation.Token);
        }
        else
        {
            var error = (await replacement).Value.ShouldBeOfType<ResourceManagerError>();
            error.Code.ShouldBe(failure == "io" ? "storeFailure" : "revisionConflict");
            error.Revision.ShouldBe(1);
        }
        log.ShouldBe(["plan added", "reconcile added", "release added"]);
        var after = (await store.GetAsync(_tenant)).ShouldNotBeNull();
        after.Revision.ShouldBe(1);
        after.Manifest.ToArray().ShouldBe(before.Manifest.ToArray());
        after.Resources.Select(item => item.Id).ShouldBe([child.Id, owner.Id, other.Id]);
        after.PendingReleases.ShouldBeEmpty();
        var read = (await manager.GetScopeAsync(_tenant)).Value.ShouldBeOfType<ResourceScopeResult>();
        read.Resources.Select(item => item.Id).ShouldBe([owner.Id, other.Id]);
    }

    [Theory(DisplayName = Prefix + "commit removals before release and retry only unconfirmed IDs after cancellation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithCancelledRelease_ShouldSucceedAndRetryPendingRemovals(bool throws)
    {
        using var cancellation = new CancellationTokenSource();
        var log = new List<string>();
        var store = new RejectingStore();
        Task<ResourceManagerSnapshot?>? observed = null;
        var first = new TestResource("first");
        var child = new TestResource("child", TestResource.Children);
        var owner = new TestResource("owner");
        var last = new TestResource("last");
        var provider = new RecordingProvider(TestResource.Owners, log)
        {
            Plan = resource => new ProviderResourcePlan { Children = resource.Id == owner.Id ? [child] : [] },
            Release = operation =>
            {
                observed ??= store.GetAsync(_tenant).AsTask();
                if (!cancellation.IsCancellationRequested && operation.Resource.Id == owner.Id)
                {
                    cancellation.Cancel();
                    if (throws)
                    {
                        throw new OperationCanceledException(cancellation.Token);
                    }
                }
                return true;
            }
        };
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name).UseStore(store)
            .AddPlatform(new TestPlatform(provider, new RecordingProvider(TestResource.Children, log))).Build();
        (await manager.DeployAsync(Model(first, owner, last))).Value.ShouldBeOfType<ResourceDeployResult>();
        log.Clear();

        var result = (await manager.DeployAsync(Model(), 1, cancellation.Token)).Value.ShouldBeOfType<ResourceDeployResult>();

        result.Revision.ShouldBe(2);
        log.ShouldBe(["release last", "release owner"]);
        var committed = (await observed.ShouldNotBeNull()).ShouldNotBeNull();
        committed.Revision.ShouldBe(2);
        committed.Resources.ShouldBeEmpty();
        committed.PendingReleases.Select(item => item.Id).ShouldBe([first.Id, child.Id, owner.Id, last.Id]);
        committed.PendingReleases[1].Owner.ShouldBe(owner.Id);
        ResourceId[] remaining = throws ? [first.Id, child.Id, owner.Id] : [first.Id, child.Id];
        result.Diagnostics.ShouldAllBe(item => item.Severity == ResourceDiagnosticSeverity.Warning && item.Code == "ReleaseIncomplete");
        result.Diagnostics.Select(item => item.Resource!.Value).ShouldBe(remaining);
        var amended = (await store.GetAsync(_tenant)).ShouldNotBeNull();
        amended.Revision.ShouldBe(2);
        amended.PendingReleases.Select(item => item.Id).ShouldBe(remaining);
        log.Clear();
        (await manager.DeployAsync(Model(), 2)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(3);
        log.ShouldBe(remaining.Reverse().Select(id => "release " + id.Name.Value));
        (await store.GetAsync(_tenant)).ShouldNotBeNull().PendingReleases.ShouldBeEmpty();
    }

    [Fact(DisplayName = Prefix + "release a removed owner before a child still pending from an earlier revision")]
    public async Task DeployAsync_WithPreviouslyPendingChild_ShouldReleaseItsOwnerFirst()
    {
        var log = new List<string>();
        var child = new TestResource("child", TestResource.Children);
        var keepChild = true;
        var owners = new RecordingProvider(TestResource.Owners, log)
        {
            Plan = _ => new ProviderResourcePlan { Children = keepChild ? [child] : [] }
        };
        var release = false;
        var children = new RecordingProvider(TestResource.Children, log) { Release = _ => release };
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(owners, children)).Build();
        var original = Model(new TestResource("owner"));
        (await manager.DeployAsync(original)).Value.ShouldBeOfType<ResourceDeployResult>();
        keepChild = false;
        (await manager.DeployAsync(original, 1)).Value.ShouldBeOfType<ResourceDeployResult>().Diagnostics
            .ShouldHaveSingleItem().Code.ShouldBe("ReleaseIncomplete");
        log.Clear();
        release = true;

        var result = (await manager.DeployAsync(Model(), 2)).Value.ShouldBeOfType<ResourceDeployResult>();

        result.Revision.ShouldBe(3);
        result.Diagnostics.ShouldBeEmpty();
        log.ShouldBe(["release owner", "release child"]);
        (await manager.Context.Store.GetAsync(_tenant)).ShouldNotBeNull().PendingReleases.ShouldBeEmpty();
    }

    [Fact(DisplayName = Prefix + "preserve a committed revision or the original exception if the writer lease throws on disposal")]
    public async Task DeployAsync_WithThrowingWriterDisposal_ShouldPreserveTheOutcome()
    {
        var store = new RejectingStore { FailWriterRelease = true };
        await using var manager = Open(store, new RecordingProvider(TestResource.Owners, []));
        var model = Model(new TestResource("item"));

        var result = (await manager.DeployAsync(model, 0)).Value.ShouldBeOfType<ResourceDeployResult>();

        result.Revision.ShouldBe(1);
        var warning = result.Diagnostics.ShouldHaveSingleItem();
        warning.Code.ShouldBe("WriterReleaseFailed");
        warning.Severity.ShouldBe(ResourceDiagnosticSeverity.Warning);
        warning.Message.ShouldContain(_tenant.Value);
        var failure = new InvalidOperationException();
        store.CommitException = failure;
        (await Should.ThrowAsync<InvalidOperationException>(() => manager.DeployAsync(model, 1).AsTask())).ShouldBeSameAs(failure);
        (await store.GetAsync(_tenant)).ShouldNotBeNull().Revision.ShouldBe(1);
    }

    [Theory(DisplayName = Prefix + "preserve the successful deployment when the pending release amendment fails")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithFailedReleaseAmendment_ShouldWarnAndRetryConfirmedReleases(bool throws)
    {
        var log = new List<string>();
        var store = new RejectingStore { RejectAmend = !throws, FailAmend = throws };
        var removed = new TestResource("removed");
        await using var manager = Open(store, new RecordingProvider(TestResource.Owners, log));
        (await manager.DeployAsync(Model(removed))).Value.ShouldBeOfType<ResourceDeployResult>();
        log.Clear();

        var result = (await manager.DeployAsync(Model(), 1)).Value.ShouldBeOfType<ResourceDeployResult>();

        result.Revision.ShouldBe(2);
        var warning = result.Diagnostics.ShouldHaveSingleItem();
        warning.Severity.ShouldBe(ResourceDiagnosticSeverity.Warning);
        warning.Code.ShouldBe("ReleaseAmendFailed");
        warning.Resource.ShouldBe(removed.Id);
        log.ShouldBe(["release removed"]);
        var snapshot = (await store.GetAsync(_tenant)).ShouldNotBeNull();
        snapshot.Revision.ShouldBe(2);
        snapshot.Resources.ShouldBeEmpty();
        snapshot.PendingReleases.ShouldHaveSingleItem().Id.ShouldBe(removed.Id);
        store.RejectAmend = store.FailAmend = false;
        (await manager.DeployAsync(Model(), 2)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(3);
        log.ShouldBe(["release removed", "release removed"]);
        (await store.GetAsync(_tenant)).ShouldNotBeNull().PendingReleases.ShouldBeEmpty();
    }

    [Theory(DisplayName = Prefix + "report every unrecorded ID after recovery loses its amendments or cannot read the winner")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithInconclusiveRecovery_ShouldWarnWithoutReplacingConflict(bool unreadable)
    {
        var store = new RejectingStore { RejectAmend = true, FailWinnerRead = unreadable };
        var log = new List<string>();
        var previous = new TestResource("previous");
        var first = new TestResource("first");
        var second = new TestResource("second");
        var confirmed = new TestResource("confirmed");
        var provider = new RecordingProvider(TestResource.Owners, log)
        {
            Release = context => context.Resource.Id == confirmed.Id
        };
        await using var manager = Open(store, provider);
        (await manager.DeployAsync(Model(previous))).Value.ShouldBeOfType<ResourceDeployResult>();
        store.RejectCommit = true;
        log.Clear();

        var result = (await manager.DeployAsync(Model(previous, first, second, confirmed), 1)).Value.ShouldBeOfType<ResourceManagerError>();

        result.Code.ShouldBe("revisionConflict");
        result.Revision.ShouldBe(1);
        store.AmendAttempts.ShouldBe(unreadable ? 0 : 2);
        string[] releases = unreadable ? [] : ["release confirmed", "release second", "release first"];
        log.Where(entry => entry.StartsWith("release", StringComparison.Ordinal)).ShouldBe(releases);
        var warnings = result.Diagnostics.Where(item => item.Code == "RecoveryIncomplete").ToArray();
        ResourceId[] unrecorded = unreadable ? [previous.Id, first.Id, second.Id, confirmed.Id] : [first.Id, second.Id];
        warnings.Select(item => item.Resource!.Value).ShouldBe(unrecorded);
        foreach (var warning in warnings)
        {
            warning.Severity.ShouldBe(ResourceDiagnosticSeverity.Warning);
            warning.Message.ShouldContain(warning.Resource!.Value.ToString());
        }
        store.FailWinnerRead = false;
        var snapshot = (await store.GetAsync(_tenant)).ShouldNotBeNull();
        snapshot.Revision.ShouldBe(1);
        snapshot.Resources.ShouldHaveSingleItem().Id.ShouldBe(previous.Id);
        snapshot.PendingReleases.ShouldBeEmpty();
    }

    private static ResourceManagerApplication Open(RejectingStore store, RecordingProvider provider)
        => ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name).UseStore(store)
            .AddPlatform(new TestPlatform(provider)).Build();

    private static ResourceModel Model(params TestResource[] resources)
    {
        var builder = new ResourceModelBuilder(_tenant);
        foreach (var resource in resources)
        {
            builder.AddResource(resource);
        }
        return builder.Build();
    }
}
