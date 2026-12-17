using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.ResourceManager.Storage;
using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Internal;

internal sealed class InProcessVolumeResourceProvider : VolumeResourceProvider
{
    private readonly string _contentRoot;
    private readonly Func<bool> _isDisposed;

    internal InProcessVolumeResourceProvider(string contentRoot, Func<bool> isDisposed)
    {
        _contentRoot = contentRoot;
        _isDisposed = isDisposed;
    }

    protected override Task<ProviderResourcePlan> PlanAsync(VolumeResource volume, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ProviderResourcePlan());
    }

    public override ValueTask<ProviderResourceReconcileResult> ReconcileAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_isDisposed())
        {
            return ValueTask.FromResult(InProcessDiagnostics.Failed(context.Address, nameof(InProcessErrorMessages.PlatformDisposed),
                InProcessErrorMessages.PlatformDisposed));
        }

        if (context.Resource is not VolumeResource { Properties: not null })
        {
            return ValueTask.FromResult(InProcessDiagnostics.Failed(context.Address, nameof(InProcessErrorMessages.PropertiesMissing),
                InProcessErrorMessages.PropertiesMissing, "properties"));
        }

        string path = GetPath(_contentRoot, context.Address);
        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ValueTask.FromResult(InProcessDiagnostics.Failed(context.Address, nameof(InProcessErrorMessages.VolumeDirectoryFailed),
                string.Format(CultureInfo.CurrentCulture, InProcessErrorMessages.VolumeDirectoryFailed, exception.Message)));
        }
        return ValueTask.FromResult(new ProviderResourceReconcileResult
        {
            State = ProviderResourceReconcileState.Ready,
            Outputs = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = Path.GetFileName(path) },
        });
    }

    public override ValueTask<bool> ReleaseAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.Resource is not VolumeResource volume)
        {
            return ValueTask.FromResult(false);
        }
        if (volume.Properties is null || volume.Properties.Reclaim == VolumeReclaim.Retain)
        {
            return ValueTask.FromResult(true);
        }

        try
        {
            Directory.Delete(GetPath(_contentRoot, context.Address), recursive: true);
            return ValueTask.FromResult(true);
        }
        catch (DirectoryNotFoundException)
        {
            return ValueTask.FromResult(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ValueTask.FromResult(false);
        }
    }

    internal static string GetPath(string contentRoot, ResourceAddress address)
    {
        // Hash the whole address so the same volume name in another tenant or application gets a distinct directory.
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(address.Value)));
        return Path.Combine(contentRoot, "volume-" + hash);
    }
}
