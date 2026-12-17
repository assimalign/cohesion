using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Tests;

/// <summary>
/// Verifies local volume reconciliation and release.
/// </summary>
public sealed class InProcessVolumeTests
{
    [Fact(DisplayName = TestResources.DisplayPrefix + "Volume: Should diagnose missing properties and allow repeated release")]
    public async Task ReconcileAsync_WithoutProperties_ShouldReportPropertiesMissingAndAllowRelease()
    {
        await using var platform = new InProcessPlatform(new Dictionary<string, Func<string?, string[], Task<int>>>(), Path.GetTempPath());
        var provider = platform.Providers.Single(item => item.Category == ResourceCategory.StorageVolume);
        var resource = new VolumeResource("data");
        resource.Properties = null;
        var context = TestResources.Context(resource);

        var result = await provider.ReconcileAsync(context);

        result.State.ShouldBe(ProviderResourceReconcileState.Failed);
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("PropertiesMissing");
        diagnostic.Path.ShouldBe("properties");
        (await provider.ReleaseAsync(context)).ShouldBeTrue();
        (await provider.ReleaseAsync(context)).ShouldBeTrue();
    }

    [Theory(DisplayName = TestResources.DisplayPrefix + "Volume: Should preserve data on reconcile and apply the reclaim policy on release")]
    [InlineData(VolumeReclaim.Retain, true)]
    [InlineData(VolumeReclaim.Delete, false)]
    public async Task Release_Volume_ShouldApplyReclaimPolicy(VolumeReclaim reclaim, bool remains)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await using var platform = new InProcessPlatform(new Dictionary<string, Func<string?, string[], Task<int>>>(), root.FullName);
            var provider = platform.Providers.Single(provider => provider.Category == ResourceCategory.StorageVolume);
            var volume = new VolumeResource("data");
            volume.Properties!.Reclaim = reclaim;
            var context = TestResources.Context(volume);

            var first = await provider.ReconcileAsync(context);
            first.State.ShouldBe(ProviderResourceReconcileState.Ready);
            string directory = Path.Combine(root.FullName, first.Outputs["name"]);
            Directory.Exists(directory).ShouldBeTrue();
            string data = Path.Combine(directory, "data.txt");
            await File.WriteAllTextAsync(data, "contents");

            var second = await provider.ReconcileAsync(context);
            second.Outputs["name"].ShouldBe(first.Outputs["name"]);
            (await File.ReadAllTextAsync(data)).ShouldBe("contents");

            (await provider.ReleaseAsync(context)).ShouldBeTrue();
            Directory.Exists(directory).ShouldBe(remains);
            File.Exists(data).ShouldBe(remains);
            (await provider.ReleaseAsync(context)).ShouldBeTrue();

            await platform.DisposeAsync();
            (await provider.ReconcileAsync(context)).Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("PlatformDisposed");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
