using System;

using Assimalign.Cohesion.Database.Indexing.Internal;

namespace Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

/// <summary>
/// The memory budget of a statement, as an <see cref="IndexEntryRun"/> sees it.
/// </summary>
internal sealed class EntryRunBudget
{
    private readonly long _limit;

    internal EntryRunBudget(long limit)
    {
        _limit = limit;
    }

    internal long Used { get; set; }

    internal long Peak { get; private set; }

    /// <summary>
    /// Every reservation so far, whether it was released or not.
    /// </summary>
    internal long Reserved { get; private set; }

    internal IndexEntryRun Open() => new(_limit, bytes => bytes <= _limit - Used, Reserve, bytes => Used -= bytes);

    private void Reserve(long bytes)
    {
        if (bytes > _limit - Used) { throw new InvalidOperationException("over the budget"); }
        Used += bytes;
        Reserved += bytes;
        Peak = Math.Max(Peak, Used);
    }
}
