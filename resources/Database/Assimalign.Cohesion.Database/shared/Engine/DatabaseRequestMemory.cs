using System;
using System.Buffers.Binary;
using System.Numerics;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

// Deviates from the namespace-matches-assembly rule: shared engine code retains its owning namespace.
namespace Assimalign.Cohesion.Database;

// Estimates what the parameters of an execute request need once they are decoded. The lengths and
// counts in the request are enough, so a request over its limit is refused before anything of it
// is decoded. The encoded bytes are not part of the estimate: a frame bounds them already.
internal static class DatabaseRequestMemory
{
    // No byte of a request can grow by more than this. The worst case is an array of NULL cells:
    // one bit for a cell that takes 24 bytes, and in SQL 8 more.
    private const int maximumGrowth = 256;

    // Two dictionaries are made for the announced number of parameters: the encoded and the decoded ones.
    private const int entryBytes = 56;

    // The headers of the parameter's name and of its encoded copy.
    private const int parameterBytes = 72;

    // What a server allows for the values of one request. A budget set far below an ordinary
    // request still has to let the statement start that execution then refuses.
    internal static long Limit(long budget) => Math.Max(budget, 1024 * 1024);

    internal static bool Exceeds(ReadOnlySpan<byte> payload, long limit, Func<ReadOnlySpan<byte>, long> measureValue)
        => MayExceed(payload.Length, limit) && Measure(payload, measureValue) > limit;

    // Ordinary requests are far below the limit whatever they carry, and are not walked at all.
    internal static bool MayExceed(int length, long limit) => length > limit / maximumGrowth;

    // The statement of a request whose parameters are left alone.
    internal static string ReadStatement(ReadOnlySpan<byte> payload)
    {
        int position = 0;
        return ProtocolPayload.ReadString(payload, ref position);
    }

    // SQL, Key-Value and Graph frame an execute request alike: the statement, the number of
    // parameters, then a name and an encoded value for each. A malformed request counts as far as
    // it can be read, because the decoder reads as far before it reports the fault.
    internal static long Measure(ReadOnlySpan<byte> payload, Func<ReadOnlySpan<byte>, long> measureValue)
    {
        if (!TryTake(ref payload, out _) || !TryReadCount(ref payload, out int count)) { return 0; }
        long bytes = (long)entryBytes * Math.Min(count, payload.Length / (2 * sizeof(int)));
        for (int i = 0; i < count; i++)
        {
            if (!TryTake(ref payload, out var name) || !TryTake(ref payload, out var value)) { break; }
            bytes += parameterBytes + 2L * name.Length + measureValue(value);
        }
        return bytes;
    }

    // One value in the shared component encoding. A text has at most one UTF-16 unit for each byte.
    internal static long Component(ReadOnlySpan<byte> encoded)
        => encoded.IsEmpty ? 0 : (DatabaseType)encoded[0] switch
        {
            DatabaseType.Null => 0,
            DatabaseType.String => 24 + 2L * (encoded.Length - EscapedZeros(encoded)),
            DatabaseType.Binary => 24L + encoded.Length - EscapedZeros(encoded),
            DatabaseType.Vector => 56L + encoded.Length,
            DatabaseType.Array => ArrayComponent(encoded),
            DatabaseType.Geometry or DatabaseType.Geography => SpatialComponent(encoded),
            _ => 32,
        };

    // The type, the element type, the number of cells, one bit for each NULL cell, the other cells.
    internal static bool TryReadArray(ReadOnlySpan<byte> encoded, out int count, out int present, out ReadOnlySpan<byte> cells)
    {
        const int header = 2 + sizeof(int);
        count = present = 0;
        cells = default;
        if (encoded.Length < header || encoded[0] != (byte)DatabaseType.Array) { return false; }
        count = BinaryPrimitives.ReadInt32BigEndian(encoded[2..]);
        // The decoder refuses these two before it makes the array.
        if ((uint)count > ushort.MaxValue || encoded.Length - header < (count + 7) / 8) { return false; }
        var nulls = encoded.Slice(header, (count + 7) / 8);
        cells = encoded[(header + nulls.Length)..];
        present = count;
        foreach (byte bits in nulls) { present -= BitOperations.PopCount(bits); }
        return true;
    }

    // A zero byte of a text or a binary value is written as two.
    internal static int EscapedZeros(ReadOnlySpan<byte> encoded) => encoded.Count([(byte)0x00, (byte)0xff]);

    private static long ArrayComponent(ReadOnlySpan<byte> encoded)
    {
        if (!TryReadArray(encoded, out int count, out int present, out var cells)) { return 0; }
        return 24 + (DatabaseType)encoded[1] switch
        {
            DatabaseType.Boolean or DatabaseType.Int8 => 2L * count,
            DatabaseType.Int16 => 4L * count,
            DatabaseType.Int32 or DatabaseType.Float32 or DatabaseType.Date => 8L * count,
            DatabaseType.Int64 or DatabaseType.Float64 or DatabaseType.Time or DatabaseType.DateTime or DatabaseType.TimeSpan => 16L * count,
            DatabaseType.Guid => 20L * count,
            DatabaseType.Decimal or DatabaseType.DateTimeOffset => 24L * count,
            DatabaseType.String or DatabaseType.Character or DatabaseType.Json => 8L * count + 24L * present + 2L * (cells.Length - EscapedZeros(cells)),
            DatabaseType.Binary or DatabaseType.JsonBinary => 8L * count + 24L * present + cells.Length - EscapedZeros(cells),
            _ => 0,
        };
    }

    // A coordinate takes as much as its encoding. A shape takes at least nine encoded bytes, and the
    // decoder refuses a value of more than 4,096 shapes.
    private static long SpatialComponent(ReadOnlySpan<byte> encoded)
        => encoded.Length + 112L * Math.Min(1 + encoded.Length / 9, 4096);

    private static bool TryReadCount(ref ReadOnlySpan<byte> payload, out int count)
    {
        if (!BinaryPrimitives.TryReadInt32BigEndian(payload, out count) || count < 0) { return false; }
        payload = payload[sizeof(int)..];
        return true;
    }

    private static bool TryTake(ref ReadOnlySpan<byte> payload, out ReadOnlySpan<byte> bytes)
    {
        bytes = default;
        if (!TryReadCount(ref payload, out int length) || length > payload.Length) { return false; }
        bytes = payload[..length];
        payload = payload[length..];
        return true;
    }
}
