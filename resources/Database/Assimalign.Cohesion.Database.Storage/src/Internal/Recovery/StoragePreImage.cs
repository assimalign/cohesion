namespace Assimalign.Cohesion.Database.Storage.Internal;

/// <summary>
/// A copy of the page, its encoded runs or the location of its spilled image. The dictionary key
/// supplies the page id. An allocating touch also remembers the original owner, even
/// when a later free in the same bracket clears the page's owner tag.
/// </summary>
internal readonly struct StoragePreImage
{
    // The spilled frame's LSN is the base LSN. Store it once so tracking allocations
    // fits in the same dictionary entry for every touch, including ordinary updates.
    private readonly long _offset;
    private readonly int _length;
    private readonly bool _allocated;
    private readonly bool _isCopy;
    private readonly byte[]? _bytes;
    private readonly ulong _ownerId;

    internal StoragePreImage(byte[]? bytes, long baseLsn, ulong? allocationOwnerId,
        bool isCopy = false)
    {
        _bytes = bytes;
        _isCopy = isCopy;
        BaseLsn = baseLsn;
        _allocated = allocationOwnerId.HasValue;
        _ownerId = allocationOwnerId.GetValueOrDefault();
    }

    internal StoragePreImage(StorageJournalLocation location, ulong? allocationOwnerId)
        : this(null, location.Lsn, allocationOwnerId)
    {
        _offset = location.Offset;
        _length = location.Length;
    }

    // A run encoding can also be exactly Page.Size bytes.
    internal byte[]? Copy => _isCopy ? _bytes : null;
    internal byte[]? Runs => _isCopy ? null : _bytes;
    internal long BaseLsn { get; }
    internal StorageJournalLocation Location => new(BaseLsn, _offset, _length);
    internal ulong? AllocationOwnerId => _allocated ? _ownerId : null;

    /// <summary>
    /// Gets whether the pre-image lives in the journal rather than in memory.
    /// </summary>
    public bool IsSpilled => _bytes is null;
}
