using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Platforms;
using Assimalign.Cohesion.Fabric.ResourceManager.InProcess;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess.Internal;

internal sealed class UrlTrackingInProcessPlatform : IResourceManagerPlatform
{
    private readonly ConcurrentDictionary<ResourceAddress, string> _urls = new();

    internal UrlTrackingInProcessPlatform(InProcessPlatform platform)
    {
        Name = platform.Name;
        Providers = Array.AsReadOnly(platform.Providers
            .Select(provider => provider.Category == ResourceCategory.Workload ? new Workload(provider, _urls) : provider)
            .ToArray());
    }

    public PlatformName Name { get; }

    public IReadOnlyList<IResourceManagerProvider> Providers { get; }

    internal IEnumerable<(ResourceAddress Address, string Url)> GetUrls(ResourceScope scope)
        => _urls.Where(entry => entry.Key.Scope.GetPath() == scope.GetPath())
            .OrderBy(static entry => entry.Key.Value, StringComparer.Ordinal)
            .Select(static entry => (entry.Key, entry.Value));

    private sealed class Workload : IResourceManagerProvider
    {
        private readonly IResourceManagerProvider _inner;
        private readonly ConcurrentDictionary<ResourceAddress, string> _urls;

        internal Workload(IResourceManagerProvider inner, ConcurrentDictionary<ResourceAddress, string> urls)
        {
            _inner = inner;
            _urls = urls;
        }

        public ResourceCategory Category => _inner.Category;

        public Task<ProviderResourcePlan> PlanAsync(Resource resource, CancellationToken cancellationToken = default)
            => _inner.PlanAsync(resource, cancellationToken);

        public async ValueTask<bool> ReleaseAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
        {
            bool released = await _inner.ReleaseAsync(context, cancellationToken).ConfigureAwait(false);
            // A draining workload was removed from the submitted model.
            _urls.TryRemove(context.Address, out _);
            return released;
        }

        public async ValueTask<ProviderResourceReconcileResult> ReconcileAsync(
            ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
        {
            var result = await _inner.ReconcileAsync(context, cancellationToken).ConfigureAwait(false);
            if (result.State == ProviderResourceReconcileState.Ready && result.Outputs.TryGetValue("url", out var url))
            {
                _urls[context.Address] = url;
            }
            else
            {
                _urls.TryRemove(context.Address, out _);
            }
            return result;
        }
    }
}
