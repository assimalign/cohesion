using System;
using System.Collections.Generic;
using System.Threading;

namespace Assimalign.Cohesion.Database.Storage;

public abstract partial class Storage
{
    // Immutable in the hands of a scan. RegisterOwnerPage and ReleasePage invalidate the
    // directory under _ownerLock, so later scans see the change and open scans keep their ids.
    private Dictionary<ulong, long[]>? _unitScanPages;

    /// <summary>
    /// Opens a scan that lends the reader one record at a time from a copy of its owner's page.
    /// </summary>
    /// <param name="ownerId">The owner to scan, or zero for untagged pages.</param>
    /// <param name="cancellationToken">Checked at each page and within long runs of slots.</param>
    /// <returns>A scan to dispose after use. Each record expires on the next move.</returns>
    public StorageUnitScan GetUnitScan(ulong ownerId, CancellationToken cancellationToken = default)
        => new(this, ScanPages(ownerId), ownerId, 0, null, cancellationToken);

    /// <summary>
    /// Opens a scan that lends the reader records admitted by a filter on their first bytes.
    /// </summary>
    /// <param name="ownerId">The owner to scan, or zero for untagged pages.</param>
    /// <param name="prefixLength">The maximum number of bytes to offer the filter.</param>
    /// <param name="filter">Decides once per live slot, after confirmation and unpinning.</param>
    /// <param name="cancellationToken">Checked at each page and within long runs of slots.</param>
    /// <returns>A scan to dispose after use. Each record expires on the next move.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="prefixLength"/> is outside the range 1 through 256.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="filter"/> is null.</exception>
    public StorageUnitScan GetUnitScan(ulong ownerId, int prefixLength, StorageUnitFilter filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(prefixLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(prefixLength,
            StorageUnitIterator.MaxPrefixLength);
        ArgumentNullException.ThrowIfNull(filter);
        return new(this, ScanPages(ownerId), ownerId, prefixLength, filter, cancellationToken);
    }

    private long[] ScanPages(ulong ownerId)
    {
        lock (_ownerLock)
        {
            if (_unitScanPages is not null && _unitScanPages.TryGetValue(ownerId, out var pages))
            {
                return pages;
            }

            var snapshot = SnapshotOwnerPages(ownerId);
            if (snapshot.Length != 0)
            {
                (_unitScanPages ??= new()).Add(ownerId, snapshot);
            }
            return snapshot;
        }
    }
}
