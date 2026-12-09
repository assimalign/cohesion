using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Tests;

/// <summary>
/// Verifies local volume reconciliation and release.
/// </summary>
public sealed class InProcessVolumeTests
{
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
            volume.Properties.Reclaim = reclaim;
            var context = TestResources.Context(volume);

            var first = await provider.ReconcileAsync(context);
            first.State.ShouldBe(ResourceReconcileState.Ready);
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
