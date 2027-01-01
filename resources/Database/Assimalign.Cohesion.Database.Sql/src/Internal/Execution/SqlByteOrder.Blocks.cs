using System;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlByteOrder
{
    private const int tailBlockBits = 17;
    private const int tailBlockBytes = 1 << tailBlockBits;

    // The parts of the keys behind their first 16 bytes. The first block doubles while it is
    // small. A larger sort adds blocks and copies nothing, so it can fill its grant. The high
    // bits of an address give the number of a block. What is appended at once stays together.
    // When it is longer than a quarter of a block it gets an array of its own size, which
    // stands under each number that it covers.
    private readonly record struct TailBlock(byte[] Bytes, int Start);

    private byte[] _tails = [];
    private TailBlock[]? _tailBlocks;
    private int _nextBlock = tailBlockBytes;
    private int _numbers;
    private int _used;
    private int _end;
    // The room at the end of a block that a later append left.
    private int _open;
    private int _openEnd;
    private int _stored;
    private int _garbage;

    private Span<byte> Stored(int address)
    {
        if (_tailBlocks is not { } blocks) { return _tails.AsSpan(address); }
        ref var block = ref blocks[address >> tailBlockBits];
        return block.Bytes.AsSpan(address - block.Start);
    }

    // A refusal leaves every stored byte and every count as it was.
    private void AddRoom(long size, long target = 0)
    {
        if (_openEnd - _open >= size)
        {
            (_used, _end, _open, _openEnd) = (_open, _openEnd, _used, _end);
            return;
        }
        long needed = _used + size;
        if (_tailBlocks is null && needed <= tailBlockBytes)
        {
            int doubled = (int)Math.Min(tailBlockBytes, Math.Max(Math.Max(needed, target), Math.Max(128, 2L * _tails.Length)));
            if (TryReserve(BufferBytes(doubled)))
            {
                long prior = BufferBytes(_tails.Length);
                var next = new byte[doubled];
                _tails.AsSpan(0, _used).CopyTo(next);
                _tails = next;
                _end = doubled;
                _numbers = 1;
                Return(prior);
                return;
            }
        }
        int number = _numbers;
        int count = (int)((size + tailBlockBytes - 1) >> tailBlockBits);
        if ((long)number + count > int.MaxValue >> tailBlockBits)
        {
            // Every address is taken. The caller goes on as after any other refusal.
            throw SqlExecutionException.StatementMemoryBudget(int.MaxValue);
        }
        if (number != 0) { Number(number, number + count); }
        bool alone = size > tailBlockBytes / 4;
        // Near the end of the grant a smaller block still fits.
        int capacity = (int)(alone ? size : Math.Max(size, _nextBlock));
        while (capacity > size && !TryReserve(BufferBytes(capacity))) { capacity = (int)Math.Max(size, capacity / 2); }
        if (capacity == size) { Reserve(BufferBytes(capacity)); }
        if (!alone) { _nextBlock = (int)Math.Min(tailBlockBytes, 2L * capacity); }
        var bytes = new byte[capacity];
        if (_end - _used > _openEnd - _open) { (_open, _openEnd) = (_used, _end); }
        _numbers = number + count;
        _used = number << tailBlockBits;
        _end = _used + capacity;
        if (number == 0) { _tails = bytes; }
        else { _tailBlocks.AsSpan(number, count).Fill(new TailBlock(bytes, _used)); }
    }

    private void Number(int blocks, int needed)
    {
        int length = _tailBlocks?.Length ?? 0;
        if (length >= needed) { return; }
        int capacity = Math.Max(needed, Math.Max(8, 2 * length));
        Reserve(24L + 16L * capacity);
        var numbered = new TailBlock[capacity];
        if (_tailBlocks is null) { numbered.AsSpan(0, blocks).Fill(new TailBlock(_tails, 0)); }
        else
        {
            _tailBlocks.CopyTo(numbered, 0);
            Return(24L + 16L * length);
        }
        _tailBlocks = numbered;
    }

    // The caller gives back the charge that this returns.
    private long ReleaseTails()
    {
        long bytes = 0;
        if (_tailBlocks is not { } blocks) { bytes = BufferBytes(_tails.Length); }
        else
        {
            bytes = 24L + 16L * blocks.Length;
            for (int i = 0; i < blocks.Length && blocks[i].Bytes is { } block; i++)
            {
                if (blocks[i].Start == i << tailBlockBits) { bytes += BufferBytes(block.Length); }
            }
        }
        _tails = [];
        _tailBlocks = null;
        _numbers = _used = _end = _open = _openEnd = _stored = _garbage = 0;
        return bytes;
    }
}
