using System;
using System.Buffers.Text;
using System.Text.Unicode;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static class DocumentUnicode
{
    // JsonDocument checks syntax but defers Unicode validation until a string is
    // materialized. Check names and values in the borrowed bytes before writing.
    internal static bool IsValid(ReadOnlySpan<byte> json)
    {
        if (!Utf8.IsValid(json)) { return false; }

        bool needsLowSurrogate = false;
        while (!json.IsEmpty)
        {
            int slash = json.IndexOf((byte)'\\');
            if (needsLowSurrogate && slash != 0) { return false; }
            if (slash < 0) { break; }

            // In parsed JSON every backslash starts an escape. Skip both bytes of
            // a short escape so an escaped backslash cannot start a Unicode escape.
            json = json[(slash + 1)..];
            if (json[0] != 'u')
            {
                if (needsLowSurrogate) { return false; }
                json = json[1..];
                continue;
            }
            if (!Utf8Parser.TryParse(json.Slice(1, 4), out ushort unit, out int digits, 'X') || digits != 4) { return false; }
            if (char.IsLowSurrogate((char)unit) != needsLowSurrogate) { return false; }
            needsLowSurrogate = char.IsHighSurrogate((char)unit);
            json = json[5..];
        }
        return !needsLowSurrogate;
    }
}
