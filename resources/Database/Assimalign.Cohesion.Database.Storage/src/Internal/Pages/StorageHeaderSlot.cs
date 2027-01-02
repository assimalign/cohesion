namespace Assimalign.Cohesion.Database.Storage.Internal;


/// <summary>
/// The state one header slot of page 0 records (storage format 7).
/// </summary>
/// <param name="Generation">The header generation; the newest valid slot wins at open.</param>
/// <param name="LsnFloor">The journal's last LSN when the generation was written: the next LSN after a reopen exceeds it.</param>
/// <param name="SequenceFloor">The highest transaction sequence assigned when the generation was written.</param>
/// <param name="TotalPageCount">The number of complete data file pages covered by the flush before this slot. A shorter file indicates truncation.</param>
/// <param name="FreePageCount">The free page count (informational; open rebuilds the free-space map from page headers).</param>
/// <param name="ModifiedAtUtcTicks">When the generation was written.</param>
/// <param name="RedoLsn">The checkpoint record's LSN, or zero at creation.</param>
/// <param name="RedoOffset">The logical byte position of the checkpoint frame.</param>
/// <param name="RedoNumber">The random number of the piece containing the start of the frame.</param>
internal sealed record StorageHeaderSlot(
    long Generation,
    long LsnFloor,
    long SequenceFloor,
    long TotalPageCount,
    long FreePageCount,
    long ModifiedAtUtcTicks,
    long RedoLsn,
    long RedoOffset,
    uint RedoNumber);
