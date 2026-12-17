using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.ResourceManager.Store;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

/// <summary>
/// Verifies the writer boundary and revision continuity of both stores.
/// </summary>
public sealed class ResourceManagerStoreTests
{
    private const string Prefix = "Cohesion Test [Fabric.ResourceManager.Hosting] - ";
    private static readonly TenantId _tenant = new("contoso");
    private static readonly ApplicationId _application = new(_tenant, "storefront");

    [Theory(DisplayName = Prefix + "DeployAsync: Should preserve the last revision across deletion and reopening")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DeployAsync_AfterDelete_ShouldUseTheNextRevision(bool file, bool tenant)
    {
        ResourceScope scope = tenant ? _tenant : _application;
        var directory = Directory.CreateTempSubdirectory();
        var memory = new InMemoryResourceManagerStore();
        var model = new ResourceModelBuilder(scope).AddResource(new TestResource("api")).Build();
        try
        {
            ResourceManagerSnapshot older;
            await using (var first = Open())
            {
                (await first.DeployAsync(model, 0)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(1);
                older = (await first.Context.Store.GetAsync(scope)).ShouldNotBeNull();
                (await first.DeployAsync(model, 1)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(2);
                (await first.DeleteAsync(scope, 2)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(2);
            }

            await using var next = Open();
            var store = next.Context.Store;
            (await store.GetAsync(scope)).ShouldBeNull();
            (await store.GetLastRevisionAsync(scope)).ShouldBe(2);
            (await store.ListAsync(_tenant)).ShouldBeEmpty();
            (await store.TryCommitAsync(older, 0)).ShouldBeFalse();
            (await next.GetScopeAsync(scope)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("deploymentMissing");
            (await next.DeployAsync(model, 2)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("revisionConflict");
            (await next.DeployAsync(model, 0)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(3);
            (await next.DeleteAsync(scope, 3)).Value.ShouldBeOfType<ResourceDeployResult>();
            (await next.DeployAsync(model)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(4);
            (await store.GetLastRevisionAsync(scope)).ShouldBe(4);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        ResourceManagerApplication Open() => ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .UseStore(file ? new FileResourceManagerStore(directory.FullName) : memory)
            .AddPlatform(new TestPlatform(new RecordingProvider(TestResource.Owners, []))).Build();
    }

    [Theory(DisplayName = Prefix + "AcquireWriterAsync: Should block only a competing lease for the same scope")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquireWriterAsync_WithIndependentScopes_ShouldSerializeOnlyTheSameScope(bool file)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            IResourceManagerStore first = file ? new FileResourceManagerStore(directory.FullName) : new InMemoryResourceManagerStore();
            var second = file ? new FileResourceManagerStore(directory.FullName) : first;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<IAsyncDisposable> waiter;
            await using (await first.AcquireWriterAsync(_tenant, timeout.Token))
            {
                waiter = second.AcquireWriterAsync(_tenant, timeout.Token).AsTask();
                waiter.IsCompleted.ShouldBeFalse();
                await using var independent = await second.AcquireWriterAsync(_application, timeout.Token);
                waiter.IsCompleted.ShouldBeFalse();
                using var cancelled = new CancellationTokenSource();
                var cancelledWaiter = first.AcquireWriterAsync(_tenant, cancelled.Token).AsTask();
                await cancelled.CancelAsync();
                await Should.ThrowAsync<OperationCanceledException>(() => cancelledWaiter);
            }

            await using (await waiter.WaitAsync(timeout.Token))
            {
                timeout.IsCancellationRequested.ShouldBeFalse();
            }
            await using var retry = await first.AcquireWriterAsync(_tenant, timeout.Token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact(DisplayName = Prefix + "DeployAsync: Should hold a custom store lease across reconciliation and commit")]
    public async Task DeployAsync_WithSeparateCustomStoreClients_ShouldSerializeTheProviderEffects()
    {
        var backend = new InMemoryResourceManagerStore();
        var clock = new ReadinessTimeProvider();
        var model = new ResourceModelBuilder(_tenant).AddResource(new TestResource("owner")).Build();
        var polls = 0;
        var firstProvider = new RecordingProvider(TestResource.Owners, [])
        {
            Reconcile = _ => new ProviderResourceReconcileResult
            {
                State = ++polls == 1 ? ProviderResourceReconcileState.Pending : ProviderResourceReconcileState.Ready
            }
        };
        var secondLog = new List<string>();
        await using var first = Open(firstProvider);
        await using var second = Open(new RecordingProvider(TestResource.Owners, secondLog));

        var deployment = first.DeployAsync(model, 0).AsTask();
        var competing = second.DeployAsync(model, 0).AsTask();
        competing.IsCompleted.ShouldBeFalse();
        secondLog.ShouldBeEmpty();
        await clock.AdvanceToNextTimerAsync();

        (await deployment.WaitAsync(TimeSpan.FromSeconds(5))).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(1);
        (await competing.WaitAsync(TimeSpan.FromSeconds(5))).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("revisionConflict");
        secondLog.ShouldBeEmpty();

        ResourceManagerApplication Open(RecordingProvider provider) => ResourceManagerApplication.CreateBuilder(clock)
            .UseTenant(_tenant.Name).UseStore(new RejectingStore(backend)).AddPlatform(new TestPlatform(provider)).Build();
    }

    [Fact(DisplayName = Prefix + "TryCommitAsync: Should accept exactly one competing commit per revision across file stores")]
    public async Task TryCommitAsync_WithConcurrentFileStores_ShouldAcceptOneWriterEachRound()
    {
        const int rounds = 20;
        var directory = Directory.CreateTempSubdirectory();
        var stores = Enumerable.Range(0, 8).Select(_ => new FileResourceManagerStore(directory.FullName)).ToArray();
        var document = await ResourceDocuments.WriteAsync(new ResourceModel(_tenant, []), CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try
        {
            for (long expected = 0; expected < rounds; expected++)
            {
                var candidate = new ResourceManagerSnapshot(_tenant, expected + 1, document, [],
                    new Dictionary<ResourceOutputReference, string>());
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var revision = expected;
                var writers = Enumerable.Range(0, 32).Select(async index =>
                {
                    await start.Task;
                    return await stores[index % stores.Length].TryCommitAsync(candidate, revision, timeout.Token);
                }).ToArray();

                start.SetResult();
                var results = await Task.WhenAll(writers).WaitAsync(timeout.Token);

                results.Count(committed => committed).ShouldBe(1);
                (await stores[^1].GetAsync(_tenant, timeout.Token)).ShouldNotBeNull().Revision.ShouldBe(expected + 1);
            }

            directory.GetFiles("*.commit", SearchOption.AllDirectories).ShouldHaveSingleItem();
            await using (await stores[0].AcquireWriterAsync(_tenant, timeout.Token))
            {
                directory.GetFiles("*.writer", SearchOption.AllDirectories).ShouldHaveSingleItem();
            }
            directory.GetFiles("*.writer", SearchOption.AllDirectories).ShouldHaveSingleItem();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory(DisplayName = Prefix + "TryCommitAsync: Should amend an existing revision only under the expected comparison")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryCommitAsync_WithPendingReleases_ShouldAmendOnlyTheCurrentPositiveRevision(bool file)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            IResourceManagerStore store = file ? new FileResourceManagerStore(directory.FullName) : new InMemoryResourceManagerStore();
            var manifest = await ResourceDocuments.WriteAsync(new ResourceModel(_tenant, []), CancellationToken.None);
            var snapshot = new ResourceManagerSnapshot(_tenant, 1, manifest, [], new Dictionary<ResourceOutputReference, string>());
            var resource = new TestResource("leftover");
            var pending = new DeployedResource(resource.Id, null, ProviderResourceReconcileState.Ready,
                await ResourceDocuments.WriteAsync(resource, CancellationToken.None));
            var amended = snapshot with { PendingReleases = [pending] };

            (await store.TryCommitAsync(snapshot with { Revision = 0 }, 0)).ShouldBeFalse();
            (await store.TryCommitAsync(snapshot, 0)).ShouldBeTrue();
            (await store.TryCommitAsync(amended, 1)).ShouldBeTrue();
            var changed = amended with
            {
                Manifest = await ResourceDocuments.WriteAsync(new ResourceModelBuilder(_tenant).AddResource(resource).Build(),
                    CancellationToken.None),
                Resources = [pending],
                Outputs = new Dictionary<ResourceOutputReference, string>
                {
                    [new ResourceOutputReference(new ResourceAddress(_tenant, resource.Id), "value")] = "uncommitted"
                }
            };
            (await store.TryCommitAsync(changed, 1)).ShouldBeTrue();
            var saved = (await store.GetAsync(_tenant)).ShouldNotBeNull();
            saved.Resources.ShouldBeEmpty();
            saved.Outputs.ShouldBeEmpty();
            saved.Manifest.ToArray().ShouldBe(manifest);
            saved.Revision.ShouldBe(1);
            (await store.TryCommitAsync(snapshot, 0)).ShouldBeFalse();
            (await store.TryCommitAsync(snapshot with { Revision = 3 }, 1)).ShouldBeFalse();
            (await store.GetAsync(_tenant)).ShouldNotBeNull().PendingReleases.ShouldHaveSingleItem().Id.ShouldBe(resource.Id);
            (await store.GetLastRevisionAsync(_tenant)).ShouldBe(1);
            (await store.TryCommitAsync(snapshot with { Revision = 2 }, 1)).ShouldBeTrue();
            (await store.TryCommitAsync(amended, 1)).ShouldBeFalse();
            (await store.TryDeleteAsync(_tenant, 2)).ShouldBeTrue();
            (await store.TryCommitAsync(amended with { Revision = 2 }, 2)).ShouldBeFalse();
            (await store.GetAsync(_tenant)).ShouldBeNull();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact(DisplayName = Prefix + "ScopeWriter: Should retry only native lock contention errors for this operating system")]
    public void IsLockConflict_WithNativeErrorCodes_ShouldUseTheCurrentPlatform()
    {
        ScopeWriter.IsLockConflict(new IOException("sharing", unchecked((int)0x80070020))).ShouldBe(OperatingSystem.IsWindows());
        ScopeWriter.IsLockConflict(new IOException("lock", unchecked((int)0x80070021))).ShouldBe(OperatingSystem.IsWindows());
        ScopeWriter.IsLockConflict(new IOException("linux", 11)).ShouldBe(OperatingSystem.IsLinux());
        ScopeWriter.IsLockConflict(new IOException("bsd", 35)).ShouldBe(!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux());
        ScopeWriter.IsLockConflict(new IOException("denied", 5)).ShouldBeFalse();
        ScopeWriter.IsLockConflict(new IOException("space", 28)).ShouldBeFalse();
    }

    [Theory(DisplayName = Prefix + "ResourceScope: Should reject malformed scope paths")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("tenants/")]
    [InlineData("tenants/ ")]
    [InlineData("tenants//applications/shop")]
    [InlineData("tenants/contoso/applications/ ")]
    [InlineData("tenants/contoso/applications/Bad")]
    [InlineData("tenants/contoso/applications/store_front")]
    [InlineData("tenants/bad.name")]
    [InlineData("tenants/contoso/")]
    [InlineData("/tenants/contoso")]
    [InlineData("tenants/contoso/applications/shop/")]
    [InlineData("tenants/contoso/applications/")]
    [InlineData("tenants/contoso/unknown/storefront")]
    [InlineData("tenants/contoso/applications/storefront/extra")]
    [InlineData("accounts/contoso")]
    public void TryParse_WithInvalidPath_ShouldRefuseTheScope(string? path)
    {
        ResourceScope.TryParse(path, out _).ShouldBeFalse();
    }
}
