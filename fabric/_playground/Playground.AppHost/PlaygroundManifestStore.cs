using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric;

using ApplicationId = Assimalign.Cohesion.Fabric.ApplicationId;

namespace Playground.AppHost;

internal sealed class PlaygroundManifestStore : IApplicationRunner
{
    private readonly Dictionary<(TenantId Tenant, ApplicationId Application), ResourceModel> _manifests = [];

    public ResourceModel Get(TenantId tenantId, ApplicationId applicationId)
        => _manifests.TryGetValue((tenantId, applicationId), out var manifest)
            ? manifest
            : throw new KeyNotFoundException($"There is no manifest for tenant '{tenantId}' and application '{applicationId}'.");

    public Task RunAsync(ResourceModel manifest, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(manifest);
        _manifests[(manifest.Tenant.Id, manifest.Application.Id)] = manifest;
        return Task.CompletedTask;
    }
}
