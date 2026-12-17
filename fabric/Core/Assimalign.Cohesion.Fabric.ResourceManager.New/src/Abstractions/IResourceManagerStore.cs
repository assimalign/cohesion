using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Store;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Represents the state store 
/// </summary>
/// <remarks>
/// Revision zero denotes an absent deployment. A delete retains the last assigned revision.
/// </remarks>
public interface IResourceManagerStore
{
    /// <summary>
    /// Acquires the exclusive writer lease for one scope across all managers sharing this store.
    /// </summary>
    /// <param name="scope">The deployment whose writer to acquire.</param>
    /// <param name="cancellationToken">Cancels waiting for the writer.</param>
    /// <returns>A lease to dispose after the revision check, provider effects and commit or delete.</returns>
    ValueTask<IAsyncDisposable> AcquireWriterAsync(ResourceScope scope, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the highest revision committed for a scope, including after deletion.
    /// </summary>
    /// <param name="scope">The deployment key.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The last assigned revision, or zero when there has never been a deployment.</returns>
    ValueTask<long> GetLastRevisionAsync(ResourceScope scope, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the last committed snapshot, or null for an absent scope.
    /// </summary>
    /// <param name="scope">The tenant or application deployment.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>The current snapshot, or null when absent.</returns>
    ValueTask<ResourceManagerSnapshot?> GetAsync(ResourceScope scope, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists only deployments belonging to the specified tenant.
    /// </summary>
    /// <param name="tenant">The tenant whose deployments to list.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>The current snapshots for this tenant.</returns>
    ValueTask<IReadOnlyList<ResourceManagerSnapshot>> ListAsync(TenantId tenant, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically publishes the next revision or amends the current snapshot under the same revision check.
    /// </summary>
    /// <remarks>
    /// Compare against zero when absent. A new deployment must use one more than the last assigned
    /// revision even after deletion. For an existing deployment, a positive proposed revision equal to
    /// the expected revision amends only pending releases without advancing the revision. The store keeps
    /// the manifest, active resources and outputs unchanged. Serialize the comparison and write even
    /// for direct callers. An exception means that the snapshot was not replaced.
    /// </remarks>
    /// <param name="snapshot">The complete snapshot to publish or amend.</param>
    /// <param name="expectedRevision">The revision to compare with the current snapshot.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>True when the snapshot was published or amended.</returns>
    ValueTask<bool> TryCommitAsync(ResourceManagerSnapshot snapshot, long expectedRevision, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes an existing snapshot only at the specified revision.
    /// </summary>
    /// <param name="scope">The tenant or application deployment.</param>
    /// <param name="expectedRevision">The revision to compare with the current snapshot.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>True when the requested revision was removed.</returns>
    ValueTask<bool> TryDeleteAsync(ResourceScope scope, long expectedRevision, CancellationToken cancellationToken = default);
}
