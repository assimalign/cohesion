using System;
using System.Text.Unicode;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// A backslash in parsed JSON can occur only inside a name or string. Scan the
// borrowed bytes, skipping escaped backslashes and retaining at most one
// partial escape and a pending high surrogate across upload chunks.
[global::System.Diagnostics.DebuggerDisplay("DocumentUnicode")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DocumentUnicode.DebugView))]
internal struct DocumentUnicode
{
    private const int escapeStart = 5; // The character after a backslash precedes up to four hex digits.
    private int _remaining;
    private char _unit;
    private bool _needsLowSurrogate;

    internal static bool IsValid(ReadOnlySpan<byte> json)
    {
        // JsonDocument defers UTF-8 validation until a string is materialized.
        var check = new DocumentUnicode();
        return Utf8.IsValid(json) && check.TryAppendEscapes(json) && !check.NeedsLowSurrogate;
    }

    internal readonly bool NeedsLowSurrogate => _needsLowSurrogate;

    internal bool TryAppendEscapes(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            if (_remaining == 0)
            {
                int slash = bytes.IndexOf((byte)'\\');
                if (_needsLowSurrogate && slash != 0) { return false; }
                if (slash < 0) { break; }
                bytes = bytes[(slash + 1)..];
                _remaining = escapeStart;
                continue;
            }

            byte next = bytes[0];
            bytes = bytes[1..];
            if (_remaining == escapeStart)
            {
                if (_needsLowSurrogate && next != 'u') { return false; }
                _remaining = next == 'u' ? 4 : 0;
                _unit = default;
                continue;
            }

            // OpenWrite also carries raw bytes, so only a complete hex escape
            // identifies a code unit. The document parser checks JSON syntax.
            if (!char.IsAsciiHexDigit((char)next))
            {
                if (_needsLowSurrogate) { return false; }
                _remaining = 0;
                continue;
            }
            int digit = next <= '9' ? next - '0' : (next | 0x20) - 'a' + 10;
            _unit = (char)((_unit << 4) | digit);
            if (--_remaining != 0) { continue; }
            if (char.IsLowSurrogate(_unit) != _needsLowSurrogate) { return false; }
            _needsLowSurrogate = char.IsHighSurrogate(_unit);
        }
        return true;
    }

    private sealed class DebugView
    {
        public DebugView(DocumentUnicode value) { _ = value; }
    }
}
