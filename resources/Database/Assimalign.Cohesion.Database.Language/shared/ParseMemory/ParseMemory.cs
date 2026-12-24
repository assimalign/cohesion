using System;

// Shared source keeps the Language namespace. Each parser owns its copy of the counter.
namespace Assimalign.Cohesion.Database.Language.Internal;

internal struct ParseMemory
{
    private long _remaining;

    internal ParseMemory(long limit) => _remaining = limit;

    // Object header, length, UTF-16 characters and terminator, aligned on x64.
    internal static long StringBytes(int length) => (22L + 2L * length + 7) & ~7L;

    internal bool TryCharge(long bytes)
    {
        if (bytes > _remaining) { return false; }
        _remaining -= bytes;
        return true;
    }

    // Bound user text before formatting, which can retain a large pooled buffer.
    internal static string Preview(string text)
    {
        const int limit = 128;
        if (text.Length <= limit) { return text; }
        int end = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
        return string.Concat(text.AsSpan(0, end), "...");
    }
}
