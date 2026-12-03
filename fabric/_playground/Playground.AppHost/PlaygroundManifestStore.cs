using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric;

using ApplicationId = Assimalign.Cohesion.Fabric.ApplicationId;

namespace Playground.AppHost;

internal sealed class PlaygroundManifestStore : IApplicationRunner
{
    private readonly Dictionary<(TenantId Tenant, ApplicationId Application), ApplicationManifest> _manifests = [];

    public ApplicationManifest Get(TenantId tenantId, ApplicationId applicationId)
        => _manifests.TryGetValue((tenantId, applicationId), out var manifest)
            ? manifest
            : throw new KeyNotFoundException($"There is no manifest for tenant '{tenantId}' and application '{applicationId}'.");

    public Task RunAsync(ApplicationManifest manifest, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(manifest);
        _manifests[(manifest.TenantId, manifest.ApplicationId)] = manifest;
        return Task.CompletedTask;
    }
}
