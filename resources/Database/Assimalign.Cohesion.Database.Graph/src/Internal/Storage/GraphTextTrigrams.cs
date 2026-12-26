using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>Ordinal code-point tokens; three 21-bit scalars fit in one unsigned integer.</summary>
internal static class GraphTextTrigrams
{
    internal const int KeyLength = 9;
    private const int maxSampled = 16;

    internal static bool IsValidPattern(object? value)
    {
        if (value is not string text) { return false; }
        var remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out _, out int consumed) != OperationStatus.Done) { return false; }
            remaining = remaining[consumed..];
        }
        return true;
    }

    internal static bool CanSeek(object? value)
    {
        if (value is not string text) { return false; }
        int count = 0;
        var remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            // Ordinal predicates can compare an isolated surrogate to part of a valid pair.
            // Such patterns need a scan, rather than replacement-character tokenization.
            if (Rune.DecodeFromUtf16(remaining, out _, out int consumed) != OperationStatus.Done) { return false; }
            remaining = remaining[consumed..];
            count++;
        }
        return count >= 3;
    }

    internal static IEnumerable<IndexKey> Keys(string text, CancellationToken token, Action<long>? reserve = null, Action<int>? visit = null)
    {
        reserve?.Invoke(128);
        var seen = new HashSet<ulong>();
        ulong rolling = 0;
        int count = 0;
        foreach (var scalar in text.EnumerateRunes())
        {
            token.ThrowIfCancellationRequested();
            visit?.Invoke(1);
            rolling = Append(rolling, scalar);
            count++;
            if (count < 3 || seen.Contains(rolling)) { continue; }
            reserve?.Invoke(256); // Set capacity, owned key, change buffer and transaction undo entry.
            seen.Add(rolling);
            yield return Key(rolling);
        }
    }

    internal static ulong First(string text)
    {
        ulong trigram = 0;
        int count = 0;
        foreach (var scalar in text.EnumerateRunes())
        {
            trigram = Append(trigram, scalar);
            if (++count == 3) { break; }
        }
        return trigram;
    }

    // The distinct trigrams at up to 16 evenly spaced positions, from the first to the last.
    internal static ulong[] Sample(string text)
    {
        int positions = -2;
        foreach (var _ in text.EnumerateRunes()) { positions++; }
        var sample = new List<ulong>(Math.Min(positions, maxSampled));
        ulong rolling = 0;
        int position = -3;
        int taken = 0;
        foreach (var scalar in text.EnumerateRunes())
        {
            rolling = Append(rolling, scalar);
            position++;
            if (position < 0 || position != (positions <= maxSampled ? taken : (int)((long)taken * (positions - 1) / (maxSampled - 1)))) { continue; }
            if (!sample.Contains(rolling)) { sample.Add(rolling); }
            if (++taken == maxSampled) { break; }
        }
        return sample.ToArray();
    }

    internal static IndexKey Key(ulong trigram)
    {
        var bytes = new byte[KeyLength];
        WriteKey(bytes, trigram);
        return new IndexKey(bytes);
    }

    /// <summary>
    /// Writes a trigram's key: its number of code points and the code points.
    /// </summary>
    internal static void WriteKey(Span<byte> key, ulong trigram)
    {
        key[0] = 3;
        BinaryPrimitives.WriteUInt64BigEndian(key[1..], trigram);
    }

    /// <summary>
    /// Drops the oldest of three code points and appends one.
    /// </summary>
    internal static ulong Append(ulong trigram, Rune scalar) => ((trigram << 21) | (uint)scalar.Value) & 0x7fffffffffffffffUL;

    internal static bool Matches(object? actual, object? pattern, string operation) => actual is string text && pattern is string value && operation switch
    {
        "CONTAINS" => text.Contains(value, StringComparison.Ordinal),
        "STARTS WITH" => text.StartsWith(value, StringComparison.Ordinal),
        "ENDS WITH" => text.EndsWith(value, StringComparison.Ordinal),
        _ => string.Equals(text, value, StringComparison.Ordinal),
    };
}
