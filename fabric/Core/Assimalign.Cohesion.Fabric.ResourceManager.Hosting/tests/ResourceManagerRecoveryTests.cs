using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Actions;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

/// <summary>
/// Verifies recovery after effects and the boundary around provider and action callbacks.
/// </summary>
public sealed class ResourceManagerRecoveryTests
{
    private const string Prefix = "Cohesion Test [Fabric.ResourceManager.Hosting] - ";
    private const string Detail = "private provider exception";
    private static readonly TenantId _tenant = new("contoso");

    [Theory(DisplayName = Prefix + "DeployAsync: Should release new resources immediately after a partial failure and preserve the revision across restart")]
    [InlineData("failed")]
    [InlineData("timeout")]
    [InlineData("cancel")]
    [InlineData("exception")]
    [InlineData("null")]
    public async Task DeployAsync_AfterPartialFailure_ShouldRecoverNewResourcesAcrossRestart(string failure)
    {
        var directory = Directory.CreateTempSubdirectory();
        var clock = new ReadinessTimeProvider();
        var log = new List<string>();
        var provider = new RecordingProvider(TestResource.Owners, log)
        {
            Reconcile = operation => operation.Resource.Name == "c" ? failure switch
            {
                "timeout" or "cancel" => new ProviderResourceReconcileResult { State = ProviderResourceReconcileState.Pending },
                "exception" => throw new ArgumentException(Detail),
                "null" => null!,
                _ => new ProviderResourceReconcileResult { State = ProviderResourceReconcileState.Failed }
            } : Ready()
        };
        var first = new TestResource("a");
        first.Metadata["version"] = "original";
        var original = Model(first);
        var updated = new TestResource("a");
        updated.Metadata["version"] = "uncommitted";
        var second = new TestResource("b");
        var third = new TestResource("c");
        var replacement = Model(updated, second, third);
        using var cancellation = new CancellationTokenSource();
        try
        {
            await using (var manager = Open())
            {
                (await manager.DeployAsync(original)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(1);
                var before = (await manager.Context.Store.GetAsync(_tenant)).ShouldNotBeNull();
                var task = manager.DeployAsync(replacement, 1, cancellation.Token).AsTask();
                if (failure == "cancel")
                {
                    await clock.NextTimerAsync();
                    await cancellation.CancelAsync();
                    var exception = await Should.ThrowAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
                    exception.CancellationToken.ShouldBe(cancellation.Token);
                }
                else
                {
                    if (failure == "timeout")
                    {
                        await clock.AdvanceToNextTimerAsync();
                    }
                    var error = (await task.WaitAsync(TimeSpan.FromSeconds(5))).Value.ShouldBeOfType<ResourceManagerError>();
                    error.Revision.ShouldBe(1);
                    error.Code.ShouldBe("reconcileFailed");
                    var code = failure switch
                    {
                        "failed" => "ReconcileFailed",
                        "timeout" => "ReconcileTimedOut",
                        _ => "ProviderFailed"
                    };
                    AssertFailure(error, third.Id, code);
                }

                var recovery = (await manager.Context.Store.GetAsync(_tenant)).ShouldNotBeNull();
                recovery.Revision.ShouldBe(1);
                log.TakeLast(2).ShouldBe(["release c", "release b"]);
                log.ShouldNotContain("release a");
                recovery.Manifest.ToArray().ShouldBe(before.Manifest.ToArray());
                recovery.Resources.ShouldHaveSingleItem().Id.ShouldBe(first.Id);
                recovery.PendingReleases.ShouldBeEmpty();
                recovery.Outputs.Count.ShouldBe(before.Outputs.Count);
                recovery.Outputs.ShouldAllBe(pair => before.Outputs[pair.Key] == pair.Value);
                var read = (await manager.GetResourceAsync(new ResourceAddress(_tenant, first.Id))).Value.ShouldBeOfType<ResourceReadResult>();
                read.Resource.Metadata["version"].ShouldBe("original");
                (await manager.GetResourceAsync(new ResourceAddress(_tenant, second.Id))).Value.ShouldBeOfType<ResourceManagerError>()
                    .Code.ShouldBe("resourceMissing");
            }

            await using var reopened = Open();
            log.Clear();
            (await reopened.DeployAsync(original, 0)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("revisionConflict");
            log.ShouldBeEmpty();
            (await reopened.DeployAsync(original, 1)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(2);
            log.ShouldBe(["plan a", "reconcile a"]);
            (await reopened.Context.Store.GetAsync(_tenant)).ShouldNotBeNull().PendingReleases.ShouldBeEmpty();
            log.Clear();
            (await reopened.DeployAsync(original, 2)).Value.ShouldBeOfType<ResourceDeployResult>();
            log.ShouldBe(["plan a", "reconcile a"]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        ResourceManagerApplication Open() => ResourceManagerApplication.CreateBuilder(clock).UseTenant(_tenant.Name)
            .UseFileStore(directory.FullName).UseReadinessTimeout(TimeSpan.FromMilliseconds(25)).AddPlatform(new TestPlatform(provider)).Build();
    }

    [Fact(DisplayName = Prefix + "DeployAsync: Should preserve the winning snapshot and retain an unconfirmed release after a commit conflict")]
    public async Task DeployAsync_WithLostCommitAndFailedCleanup_ShouldKeepTheWinnerAndRecordPendingReleases()
    {
        var clock = new ReadinessTimeProvider();
        var log = new List<string>();
        var original = new TestResource("a");
        var added = new TestResource("b");
        var ready = false;
        var release = false;
        var provider = new RecordingProvider(TestResource.Owners, log)
        {
            Reconcile = operation => operation.Resource.Id == added.Id && !ready
                ? new ProviderResourceReconcileResult { State = ProviderResourceReconcileState.Pending }
                : Ready(),
            Release = _ => release ? true : throw new IOException(Detail)
        };
        await using var manager = ResourceManagerApplication.CreateBuilder(clock).UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(provider)).Build();
        var store = manager.Context.Store;
        (await manager.DeployAsync(Model(original))).Value.ShouldBeOfType<ResourceDeployResult>();
        var winner = (await store.GetAsync(_tenant)).ShouldNotBeNull() with { Revision = 2 };
        var competing = manager.DeployAsync(Model(original, added), 1).AsTask();
        var timer = await clock.NextTimerAsync();

        (await store.TryCommitAsync(winner, 1)).ShouldBeTrue();
        ready = true;
        log.Clear();
        timer.Fire();
        var conflict = (await competing.WaitAsync(TimeSpan.FromSeconds(5))).Value.ShouldBeOfType<ResourceManagerError>();

        conflict.Code.ShouldBe("revisionConflict");
        conflict.Revision.ShouldBe(2);
        AssertFailure(conflict, added.Id, "ProviderFailed");
        log.ShouldBe(["reconcile b", "release b"]);
        var recovery = (await store.GetAsync(_tenant)).ShouldNotBeNull();
        recovery.Revision.ShouldBe(2);
        recovery.Manifest.ToArray().ShouldBe(winner.Manifest.ToArray());
        recovery.Resources.ShouldHaveSingleItem().Id.ShouldBe(original.Id);
        recovery.PendingReleases.ShouldHaveSingleItem().Id.ShouldBe(added.Id);
        release = true;
        log.Clear();
        (await manager.DeployAsync(Model(original), 2)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(3);
        log.ShouldBe(["plan a", "reconcile a", "release b"]);
        (await store.GetAsync(_tenant)).ShouldNotBeNull().PendingReleases.ShouldBeEmpty();
    }

    [Theory(DisplayName = Prefix + "DeployAsync: Should translate both null plans and exceptions before effects")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DeployAsync_WithInvalidProviderPlan_ShouldNameTheFailingResource(bool child, bool returnsNull)
    {
        var owner = new TestResource("owner");
        var owned = new TestResource("child", TestResource.Children);
        var log = new List<string>();
        var owners = new RecordingProvider(TestResource.Owners, log)
        {
            Plan = _ => child ? new ProviderResourcePlan { Children = [owned] } : Fail()
        };
        var children = new RecordingProvider(TestResource.Children, log) { Plan = _ => Fail() };
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(owners, children)).Build();

        var error = (await manager.DeployAsync(Model(owner))).Value.ShouldBeOfType<ResourceManagerError>();

        error.Code.ShouldBe("reconcileFailed");
        AssertFailure(error, child ? owned.Id : owner.Id, "ProviderFailed");
        owners.Reconciled.ShouldBeEmpty();
        children.Reconciled.ShouldBeEmpty();
        (await manager.Context.Store.GetAsync(_tenant)).ShouldBeNull();

        ProviderResourcePlan Fail() => returnsNull ? null! : throw new InvalidDataException(Detail);
    }

    [Fact(DisplayName = Prefix + "DeployAsync: Should record an unconfirmed release on a failed first deployment")]
    public async Task DeployAsync_WithFirstPublishFailure_ShouldTrackAnUnreleasedChild()
    {
        var log = new List<string>();
        var owner = new TestResource("owner");
        var child = new TestResource("child", TestResource.Children);
        var owners = new RecordingProvider(TestResource.Owners, log)
        {
            Plan = _ => new ProviderResourcePlan { Children = [child] },
            Reconcile = _ => throw new InvalidOperationException(Detail)
        };
        var release = false;
        var children = new RecordingProvider(TestResource.Children, log) { Release = _ => release };
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(owners, children)).Build();

        var failure = (await manager.DeployAsync(Model(owner))).Value.ShouldBeOfType<ResourceManagerError>();

        failure.Code.ShouldBe("reconcileFailed");
        failure.Revision.ShouldBe(1);
        log.TakeLast(2).ShouldBe(["release owner", "release child"]);
        var snapshot = (await manager.Context.Store.GetAsync(_tenant)).ShouldNotBeNull();
        snapshot.Resources.ShouldBeEmpty();
        var pending = snapshot.PendingReleases.ShouldHaveSingleItem();
        pending.Id.ShouldBe(child.Id);
        pending.Owner.ShouldBe(owner.Id);
        release = true;
        log.Clear();
        (await manager.DeployAsync(Model(), 1)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(2);
        log.ShouldBe(["release child"]);
    }

    [Fact(DisplayName = Prefix + "DeployAsync: Should retry a throwing release after persisting its resource")]
    public async Task DeployAsync_WithReleaseException_ShouldCommitWithWarningAndKeepPendingRelease()
    {
        var removed = new TestResource("gone");
        var releases = 0;
        var provider = new RecordingProvider(TestResource.Owners, [])
        {
            Release = _ => ++releases > 1 ? true : throw new ArgumentException(Detail)
        };
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(provider)).Build();
        (await manager.DeployAsync(Model(removed))).Value.ShouldBeOfType<ResourceDeployResult>();

        var result = (await manager.DeployAsync(Model(), 1)).Value.ShouldBeOfType<ResourceDeployResult>();

        result.Revision.ShouldBe(2);
        var warning = result.Diagnostics.ShouldHaveSingleItem();
        warning.Code.ShouldBe("ProviderFailed");
        warning.Severity.ShouldBe(ResourceDiagnosticSeverity.Warning);
        warning.Resource.ShouldBe(removed.Id);
        warning.Message.ShouldNotContain(Detail);
        (await manager.Context.Store.GetAsync(_tenant)).ShouldNotBeNull().PendingReleases.ShouldHaveSingleItem().Id.ShouldBe(removed.Id);
        (await manager.DeleteAsync(_tenant, 2)).Value.ShouldBeOfType<ResourceDeployResult>();
        releases.ShouldBe(2);
        (await manager.Context.Store.GetAsync(_tenant)).ShouldBeNull();
    }

    [Theory(DisplayName = Prefix + "InvokeActionAsync: Should isolate action exceptions and missing results from committed state")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeActionAsync_WithBrokenCallback_ShouldNotCommit(bool missingResult)
    {
        var target = new TestResource("api");
        var address = new ResourceAddress(_tenant, target.Id);
        var provider = new RecordingProvider(TestResource.Owners, []);
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(provider)).UsePipeline(p => p.UseTenantAction(TestResource.Owners, "fail", FailAsync)).Build();
        (await manager.DeployAsync(Model(target))).Value.ShouldBeOfType<ResourceDeployResult>();

        var error = (await manager.InvokeActionAsync(address, "fail", JsonElement.Parse("null"), 1)).Value.ShouldBeOfType<ResourceManagerError>();

        error.Code.ShouldBe("actionFailed");
        error.Revision.ShouldBe(1);
        AssertFailure(error, target.Id, "ActionFailed");
        var read = (await manager.GetResourceAsync(address)).Value.ShouldBeOfType<ResourceReadResult>();
        read.Revision.ShouldBe(1);
        read.Resource.Metadata.ContainsKey("bad").ShouldBeFalse();
        provider.Reconciled.ShouldHaveSingleItem();

        async Task<ResourceActionResult> FailAsync(ResourceActionContext action, CancellationToken cancellationToken)
        {
            action.Resource.Metadata["bad"] = "unsaved";
            await Task.Yield();
            return missingResult ? default : throw new IOException(Detail);
        }
    }

    [Fact(DisplayName = Prefix + "DeployAsync: Should amend only unconfirmed releases and retry the same revision after restart")]
    public async Task DeployAsync_WithUnconfirmedCleanup_ShouldAmendPendingReleasesAcrossRestart()
    {
        var directory = Directory.CreateTempSubdirectory();
        var log = new List<string>();
        var original = new TestResource("a");
        var second = new TestResource("b");
        var third = new TestResource("c");
        var release = false;
        var provider = new RecordingProvider(TestResource.Owners, log)
        {
            Reconcile = context => context.Resource.Id == third.Id
                ? new ProviderResourceReconcileResult { State = ProviderResourceReconcileState.Failed }
                : Ready(),
            Release = context => release || context.Resource.Id != second.Id
        };
        try
        {
            await using (var first = Open())
            {
                (await first.DeployAsync(Model(original))).Value.ShouldBeOfType<ResourceDeployResult>();
                var previous = (await first.Context.Store.GetAsync(_tenant)).ShouldNotBeNull();

                var error = (await first.DeployAsync(Model(original, second, third), 1)).Value.ShouldBeOfType<ResourceManagerError>();

                error.Code.ShouldBe("reconcileFailed");
                error.Revision.ShouldBe(1);
                error.Diagnostics.Select(diagnostic => diagnostic.Code).ShouldBe(["ReconcileFailed", "ReleaseIncomplete"]);
                log.TakeLast(2).ShouldBe(["release c", "release b"]);
                var amended = (await first.Context.Store.GetAsync(_tenant)).ShouldNotBeNull();
                amended.Revision.ShouldBe(1);
                amended.Manifest.ToArray().ShouldBe(previous.Manifest.ToArray());
                amended.Resources.ShouldHaveSingleItem().Id.ShouldBe(original.Id);
                amended.Outputs.Count.ShouldBe(previous.Outputs.Count);
                amended.Outputs.ShouldAllBe(pair => previous.Outputs[pair.Key] == pair.Value);
                amended.PendingReleases.ShouldHaveSingleItem().Id.ShouldBe(second.Id);
            }

            await using var reopened = Open();
            (await reopened.Context.Store.GetAsync(_tenant)).ShouldNotBeNull().PendingReleases.ShouldHaveSingleItem().Id.ShouldBe(second.Id);
            release = true;
            log.Clear();
            (await reopened.DeployAsync(Model(original), 1)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(2);
            log.ShouldBe(["plan a", "reconcile a", "release b"]);
            (await reopened.Context.Store.GetAsync(_tenant)).ShouldNotBeNull().PendingReleases.ShouldBeEmpty();
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        ResourceManagerApplication Open() => ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .UseFileStore(directory.FullName).AddPlatform(new TestPlatform(provider)).Build();
    }

    [Theory(DisplayName = Prefix + "DeployAsync: Should compensate a failed commit and preserve the original store error")]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task DeployAsync_WithCommitIOException_ShouldReleaseNewResourcesAndReturnStoreFailure(bool released, bool failAmend)
    {
        var log = new List<string>();
        var original = new TestResource("a");
        var added = new TestResource("b");
        var provider = new RecordingProvider(TestResource.Owners, log) { Release = _ => released };
        var store = new RejectingStore();
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .UseStore(store).AddPlatform(new TestPlatform(provider)).Build();
        (await manager.DeployAsync(Model(original))).Value.ShouldBeOfType<ResourceDeployResult>();
        store.FailCommit = true;
        store.FailAmend = failAmend;
        log.Clear();

        var error = (await manager.DeployAsync(Model(original, added), 1)).Value.ShouldBeOfType<ResourceManagerError>();

        error.Code.ShouldBe("storeFailure");
        error.Revision.ShouldBe(1);
        if (failAmend)
        {
            var warning = error.Diagnostics.Single(item => item.Code == "RecoveryIncomplete");
            warning.Resource.ShouldBe(added.Id);
            warning.Severity.ShouldBe(ResourceDiagnosticSeverity.Warning);
        }
        log.ShouldBe(["plan a", "plan b", "reconcile a", "reconcile b", "release b"]);
        var previous = (await store.GetAsync(_tenant)).ShouldNotBeNull();
        previous.Revision.ShouldBe(1);
        previous.Resources.ShouldHaveSingleItem().Id.ShouldBe(original.Id);
        if (released || failAmend)
        {
            previous.PendingReleases.ShouldBeEmpty();
        }
        else
        {
            previous.PendingReleases.ShouldHaveSingleItem().Id.ShouldBe(added.Id);
        }

        store.FailCommit = false;
        (await manager.DeployAsync(Model(original, added), 1)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(2);
    }

    [Theory(DisplayName = Prefix + "DeployAsync: Should translate provider cancellation when the caller token is active")]
    [InlineData("plan")]
    [InlineData("reconcile")]
    [InlineData("release")]
    [InlineData("cleanup")]
    public async Task DeployAsync_WithProviderCancellation_ShouldReportProviderFailed(string operation)
    {
        var item = new TestResource("api");
        var provider = new RecordingProvider(TestResource.Owners, [])
        {
            Plan = _ => operation == "plan" ? throw new OperationCanceledException(Detail) : new ProviderResourcePlan(),
            Reconcile = _ => operation switch
            {
                "reconcile" => throw new OperationCanceledException(Detail),
                "cleanup" => new ProviderResourceReconcileResult { State = ProviderResourceReconcileState.Failed },
                _ => Ready()
            },
            Release = _ => operation is "release" or "cleanup" ? throw new OperationCanceledException(Detail) : true
        };
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(provider)).Build();

        var result = await manager.DeployAsync(Model(item), 0, CancellationToken.None);

        if (operation == "release")
        {
            result.Value.ShouldBeOfType<ResourceDeployResult>();
            var failure = (await manager.DeleteAsync(_tenant, 1)).Value.ShouldBeOfType<ResourceManagerError>();
            failure.Code.ShouldBe("releaseIncomplete");
            failure.Revision.ShouldBe(1);
            AssertFailure(failure, item.Id, "ProviderFailed");
        }
        else
        {
            var failure = result.Value.ShouldBeOfType<ResourceManagerError>();
            failure.Code.ShouldBe("reconcileFailed");
            if (operation == "cleanup")
            {
                failure.Revision.ShouldBe(1);
                failure.Diagnostics.Select(diagnostic => diagnostic.Code).ShouldBe(["ReconcileFailed", "ProviderFailed"]);
                failure.Diagnostics[1].Resource.ShouldBe(item.Id);
                failure.Diagnostics[1].Message.ShouldNotContain(Detail);
                var snapshot = (await manager.Context.Store.GetAsync(_tenant)).ShouldNotBeNull();
                snapshot.Resources.ShouldBeEmpty();
                snapshot.PendingReleases.ShouldHaveSingleItem().Id.ShouldBe(item.Id);
            }
            else
            {
                failure.Revision.ShouldBe(0);
                AssertFailure(failure, item.Id, "ProviderFailed");
            }
        }
    }

    [Fact(DisplayName = Prefix + "DeleteAsync: Should retry a failed delete at its original revision")]
    public async Task DeleteAsync_WithPendingRelease_ShouldKeepRevisionAndAllowRetry()
    {
        var target = new TestResource("api");
        var calls = 0;
        var provider = new RecordingProvider(TestResource.Owners, []) { Release = _ => ++calls > 1 };
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(provider)).Build();
        (await manager.DeployAsync(Model(target))).Value.ShouldBeOfType<ResourceDeployResult>();

        var failure = (await manager.DeleteAsync(_tenant, 1)).Value.ShouldBeOfType<ResourceManagerError>();

        failure.Code.ShouldBe("releaseIncomplete");
        failure.Revision.ShouldBe(1);
        var snapshot = (await manager.Context.Store.GetAsync(_tenant)).ShouldNotBeNull();
        snapshot.Revision.ShouldBe(1);
        snapshot.Resources.ShouldHaveSingleItem().Id.ShouldBe(target.Id);
        snapshot.PendingReleases.ShouldHaveSingleItem().Id.ShouldBe(target.Id);
        (await manager.GetScopeAsync(_tenant)).Value.ShouldBeOfType<ResourceScopeResult>().Resources.ShouldHaveSingleItem().Id.ShouldBe(target.Id);
        (await manager.DeleteAsync(_tenant, 1)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(1);
        calls.ShouldBe(2);
        (await manager.Context.Store.GetAsync(_tenant)).ShouldBeNull();
    }

    private static ProviderResourceReconcileResult Ready() => new()
    {
        State = ProviderResourceReconcileState.Ready,
        Outputs = new Dictionary<string, string> { ["ready"] = "yes" }
    };

    private static ResourceModel Model(params TestResource[] resources)
    {
        var builder = new ResourceModelBuilder(_tenant);
        foreach (var resource in resources)
        {
            builder.AddResource(resource);
        }
        return builder.Build();
    }

    private static void AssertFailure(ResourceManagerError error, ResourceId id, string code)
    {
        error.Message.ShouldNotContain(Detail);
        var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.Severity.ShouldBe(ResourceDiagnosticSeverity.Error);
        diagnostic.Resource.ShouldBe(id);
        diagnostic.Message.ShouldNotContain(Detail);
    }
}
