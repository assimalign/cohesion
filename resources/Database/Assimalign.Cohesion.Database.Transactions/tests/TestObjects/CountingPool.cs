using System.Buffers;
using System.Collections.Generic;

using Shouldly;

using Assimalign.Cohesion.Database.Transactions.Internal;

namespace Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

/// <summary>
/// A pool that knows which chunks of an undo ledger are out, and lends arrays that are a little larger.
/// </summary>
internal sealed class CountingPool : ArrayPool<byte>
{
    internal const int Capacity = UndoLedger.ChunkSize + 17;
    private readonly HashSet<byte[]> _live = [];
    internal int Live => _live.Count;
    internal int Returned { get; private set; }

    public override byte[] Rent(int minimumLength)
    {
        minimumLength.ShouldBe(UndoLedger.ChunkSize);
        var chunk = new byte[Capacity];
        _live.Add(chunk);
        return chunk;
    }

    public override void Return(byte[] array, bool clearArray = false)
    {
        _live.Remove(array).ShouldBeTrue();
        clearArray.ShouldBeTrue();
        Returned++;
    }
}
