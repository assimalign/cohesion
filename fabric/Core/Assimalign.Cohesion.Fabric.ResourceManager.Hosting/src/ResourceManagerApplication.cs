using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting;

/// <summary>
/// Hosts the resource manager for a single tenant.
/// </summary>
public sealed class ResourceManagerApplication : Host<ResourceManagerApplicationContext>, IResourceManagerApplication
{
    private readonly ResourceManagerOperations _operations;
    private ResourceManagerHttpService? _http;
    private IReadOnlyList<object>? _owned;

    internal ResourceManagerApplication(ResourceManagerApplicationContext context, TimeSpan readinessTimeout, TimeProvider clock,
        IReadOnlyList<object> owned)
        : base(new Options())
    {
        Context = context;
        _owned = owned;
        _operations = new ResourceManagerOperations(context, new ResourceDeployment(context, readinessTimeout, clock), null);
    }

    /// <summary>
    /// Creates a manager builder with an in-memory store and a two-minute readiness timeout.
    /// </summary>
    /// <returns>A new manager builder.</returns>
    public static ResourceManagerApplicationBuilder CreateBuilder() => new(TimeProvider.System);

    internal static ResourceManagerApplicationBuilder CreateBuilder(TimeProvider clock) => new(clock);

    /// <inheritdoc />
    public override ResourceManagerApplicationContext Context { get; }

    /// <summary>
    /// Gets the HTTP listener's bound endpoint while the manager is started.
    /// </summary>
    public IPEndPoint? HttpEndpoint => Context.State == HostState.Started && _http?.BoundEndpoint is { } bound
        ? (IPEndPoint)bound.Create(bound.Serialize())
        : null;

    internal void UseHttp(IPEndPoint endpoint) => Context.HttpService = _http = new ResourceManagerHttpService(this, endpoint);

    IResourceManagerApplicationContext IResourceManagerApplication.Context => Context;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken = default) => ((IHost)this).StartAsync(cancellationToken);

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken = default) => ((IHost)this).StopAsync(cancellationToken);

    /// <summary>
    /// Creates a caller view that checks every operation with the registered access provider.
    /// </summary>
    /// <param name="credential">The credential checked for each operation.</param>
    /// <returns>The operations bound to this caller.</returns>
    public IResourceManagerOperations AsCaller(string credential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credential);
        if (Context.AccessProvider is null)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.AccessProviderMissing);
        }
        return _operations.AsCaller(credential);
    }

    internal ResourceManagerOperations Operations => _operations;

    /// <inheritdoc />
    public ValueTask<ResourceManagerResult<ResourceDeployResult>> DeployAsync(ResourceModel model, long? expectedRevision = null,
        CancellationToken cancellationToken = default) => _operations.DeployAsync(model, expectedRevision, cancellationToken);

    /// <inheritdoc />
    public ValueTask<ResourceManagerResult<ResourceDeployResult>> DeleteAsync(ResourceScope scope, long? expectedRevision = null,
        CancellationToken cancellationToken = default) => _operations.DeleteAsync(scope, expectedRevision, cancellationToken);

    /// <inheritdoc />
    public ValueTask<ResourceManagerResult<ResourceScopeResult>> GetScopeAsync(ResourceScope scope, CancellationToken cancellationToken = default)
        => _operations.GetScopeAsync(scope, cancellationToken);

    /// <inheritdoc />
    public ValueTask<ResourceManagerResult<IReadOnlyList<ResourceScopeSummary>>> ListScopesAsync(CancellationToken cancellationToken = default)
        => _operations.ListScopesAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask<ResourceManagerResult<ResourceReadResult>> GetResourceAsync(ResourceAddress address, CancellationToken cancellationToken = default)
        => _operations.GetResourceAsync(address, cancellationToken);

    /// <inheritdoc />
    public ValueTask<ResourceManagerResult<ResourceChangeResult>> ChangeAsync(ResourceChangeRequest request,
        CancellationToken cancellationToken = default) => _operations.ChangeAsync(request, cancellationToken);

    /// <inheritdoc />
    public ValueTask<ResourceManagerResult<ResourceReadResult>> InvokeActionAsync(ResourceAddress address, ResourceName action, JsonElement input,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
        => _operations.InvokeActionAsync(address, action, input, expectedRevision, cancellationToken);

    /// <summary>
    /// Stops the host before releasing factory-created providers and platforms in reverse order.
    /// </summary>
    /// <param name="disposing">Whether to release managed instances.</param>
    /// <returns>A task that completes after all owned instances have been visited.</returns>
    /// <exception cref="AggregateException">More than one shutdown or disposal operation failed.</exception>
    protected override async ValueTask DisposeAsync(bool disposing)
    {
        if (!disposing)
        {
            await base.DisposeAsync(false).ConfigureAwait(false);
            return;
        }
        if (Interlocked.Exchange(ref _owned, null) is not { } owned)
        {
            return;
        }
        var failures = new List<Exception>();
        try
        {
            await base.DisposeAsync(true).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }
        await DisposeCreatedAsync(owned, failures).ConfigureAwait(false);
        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Throw(failures[0]);
        }
        if (failures.Count > 1)
        {
            throw new AggregateException(failures);
        }
    }

    internal static async ValueTask DisposeCreatedAsync(IReadOnlyList<object> created, List<Exception>? failures)
    {
        var disposed = new HashSet<object>(ReferenceEqualityComparer.Instance);
        for (var index = created.Count - 1; index >= 0; index--)
        {
            if (!disposed.Add(created[index]))
            {
                continue;
            }
            try
            {
                if (created[index] is IAsyncDisposable asynchronous)
                {
                    await asynchronous.DisposeAsync().ConfigureAwait(false);
                }
                else if (created[index] is IDisposable synchronous)
                {
                    synchronous.Dispose();
                }
            }
            catch (Exception exception)
            {
                failures?.Add(exception);
            }
        }
    }

    private sealed class Options : HostOptions<ResourceManagerApplicationContext>;
}
