using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

// Deviates from the namespace-matches-assembly rule: shared engine code retains its owning namespace.
namespace Assimalign.Cohesion.Database;

internal static class DatabaseWire
{
    // Check the fixed version fields before interpreting any version-specific data.
    // The refusal event includes the claimed identity when the common prefix is intact.
    internal static bool TryReadStartup(ReadOnlySpan<byte> payload, out ProtocolStartupMessage startup, out ProtocolVersion negotiated)
    {
        int position = 0;
        var version = new ProtocolVersion(ProtocolPayload.ReadUInt16(payload, ref position), ProtocolPayload.ReadUInt16(payload, ref position));
        if (!ProtocolVersion.TryNegotiate(version, out negotiated))
        {
            string database = string.Empty;
            string principal = string.Empty;
            try
            {
                database = ProtocolPayload.ReadString(payload, ref position);
                principal = ProtocolPayload.ReadString(payload, ref position);
            }
            catch (ProtocolException)
            {
                // Incompatible peers need only supply the version to receive UnsupportedVersion.
            }
            startup = new ProtocolStartupMessage(version, database, principal);
            return false;
        }

        startup = ProtocolStartupMessage.Decode(payload);
        return true;
    }

    internal static string ParseMessage(DatabaseParseException exception)
    {
        foreach (var diagnostic in exception.Diagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Error && diagnostic.Message is { } message) { return message; }
        }
        return exception.Message;
    }

    internal static byte[] ErrorDiagnostic(string code, string message)
        => new ProtocolDiagnosticsMessage([new ProtocolDiagnostic(ProtocolDiagnosticSeverity.Error, code, message, null, null, 1)]).Encode();

    // Prepare the complete bounded payload before any result or Error reaches the wire.
    internal static byte[]? PrepareDiagnostics(IReadOnlyList<Diagnostic> diagnostics)
    {
        if (diagnostics.Count == 0) { return null; }
        var entries = new List<ProtocolDiagnostic>();
        int size = sizeof(int);
        int total = 0;
        bool overflow = false;
        foreach (Diagnostic item in diagnostics)
        {
            if (item.Severity is not (DiagnosticSeverity.Warning or DiagnosticSeverity.Error)) { continue; }
            total++;
            long entrySize = DiagnosticSize(item.Code, item.Message);
            if (overflow || entries.Count == ProtocolDiagnosticsMessage.MaxEntryCount ||
                entrySize > ProtocolDiagnosticsMessage.MaxPayloadLength - size)
            {
                overflow = true;
                continue;
            }
            entries.Add(new ProtocolDiagnostic(
                item.Severity == DiagnosticSeverity.Warning ? ProtocolDiagnosticSeverity.Warning : ProtocolDiagnosticSeverity.Error,
                item.Code, item.Message, item.Start, item.End, item.Line));
            size += (int)entrySize;
        }
        if (overflow)
        {
            while (true)
            {
                string notice = FormattableString.Invariant($"Diagnostic overflow: retained the first {entries.Count} of {total} Warning/Error entries in source order; omitted the remaining {total - entries.Count}. Limits: 4096 entries and 1048576 encoded bytes.");
                if (entries.Count < ProtocolDiagnosticsMessage.MaxEntryCount &&
                    DiagnosticSize("CK07001", notice) <= ProtocolDiagnosticsMessage.MaxPayloadLength - size)
                {
                    entries.Add(new ProtocolDiagnostic(ProtocolDiagnosticSeverity.Warning, "CK07001", notice, null, null, 1));
                    break;
                }
                ProtocolDiagnostic last = entries[^1];
                size -= (int)DiagnosticSize(last.Code, last.Message);
                entries.RemoveAt(entries.Count - 1);
            }
        }
        return entries.Count == 0 ? null : new ProtocolDiagnosticsMessage(entries).Encode();
    }

    private static long DiagnosticSize(string? code, string? message)
        => 21L + System.Text.Encoding.UTF8.GetByteCount(code ?? string.Empty) + System.Text.Encoding.UTF8.GetByteCount(message ?? string.Empty);
}
