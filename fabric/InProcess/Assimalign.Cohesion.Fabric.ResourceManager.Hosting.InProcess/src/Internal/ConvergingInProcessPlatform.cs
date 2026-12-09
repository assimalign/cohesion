using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Platforms;
using Assimalign.Cohesion.Fabric.ResourceManager.InProcess;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess.Internal;

internal sealed class ConvergingInProcessPlatform : IResourceManagerPlatform
{
    private readonly ConcurrentDictionary<ResourceAddress, (string Url, bool Releasing)> _urls = new();

    internal ConvergingInProcessPlatform(InProcessPlatform platform)
    {
        Name = platform.Name;
        Providers = Array.AsReadOnly(platform.Providers
            .Select(provider => provider.Category == ResourceCategory.Workload ? new Workload(provider, _urls) : provider)
            .ToArray());
    }

    public PlatformName Name { get; }

    public IReadOnlyList<IResourceManagerProvider> Providers { get; }

    internal IEnumerable<(ResourceAddress Address, string Url)> GetUrls(ApplicationId application)
        => _urls.Where(entry => entry.Key.Application == application && !entry.Value.Releasing)
            .OrderBy(static entry => entry.Key.Value, StringComparer.Ordinal)
            .Select(static entry => (entry.Key, entry.Value.Url));

    // The resource manager applies each provider once. Keep the workload call open so its
    // dependents receive the recorded outputs within the same deploy.
    private sealed class Workload : IResourceManagerProvider
    {
        private static readonly TimeSpan _startupTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(25);

        private readonly IResourceManagerProvider _inner;
        private readonly ConcurrentDictionary<ResourceAddress, (string Url, bool Releasing)> _urls;

        internal Workload(IResourceManagerProvider inner, ConcurrentDictionary<ResourceAddress, (string Url, bool Releasing)> urls)
        {
            _inner = inner;
            _urls = urls;
        }

        public ResourceCategory Category => _inner.Category;

        public Task<ResourcePlan> PlanAsync(IResource resource, CancellationToken cancellationToken = default)
            => _inner.PlanAsync(resource, cancellationToken);

        public async ValueTask<bool> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
        {
            bool released = await _inner.ReleaseAsync(context, cancellationToken).ConfigureAwait(false);
            if (released)
            {
                _urls.TryRemove(context.Address, out _);
            }
            else if (_urls.TryGetValue(context.Address, out var url))
            {
                // A draining workload has already been removed from the model being deployed.
                _urls.TryUpdate(context.Address, (url.Url, true), url);
            }
            return released;
        }

        public async ValueTask<ResourceReconcileResult> ReconcileAsync(
            ResourceOperationContext context, CancellationToken cancellationToken = default)
        {
            long started = Stopwatch.GetTimestamp();
            while (true)
            {
                var result = await _inner.ReconcileAsync(context, cancellationToken).ConfigureAwait(false);
                if (result.State == ResourceReconcileState.Ready && result.Outputs.TryGetValue("url", out var url))
                {
                    _urls[context.Address] = (url, false);
                }
                else
                {
                    _urls.TryRemove(context.Address, out _);
                }
                if (result.State != ResourceReconcileState.Pending)
                {
                    return result;
                }
                if (Stopwatch.GetElapsedTime(started) >= _startupTimeout)
                {
                    return new ResourceReconcileResult
                    {
                        State = ResourceReconcileState.Failed,
                        Diagnostics =
                        [
                            .. result.Diagnostics,
                            new ResourceDiagnostic(ResourceDiagnosticSeverity.Error,
                                nameof(InProcessHostErrorMessages.ReadinessTimedOut), InProcessHostErrorMessages.ReadinessTimedOut)
                            {
                                Resource = context.Address.Resource,
                            },
                        ],
                    };
                }
                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
