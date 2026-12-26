using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;

using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;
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

    // The last answer of a session whose database was closed or dropped beside it.
    internal static string PrepareClosedDatabase(string database, out byte[] diagnostics)
    {
        string message = string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.SessionDatabaseClosed, database);
        diagnostics = ErrorDiagnostic("CK07006", message);
        return message;
    }

    internal static byte[] EncodeError(ProtocolErrorCode code, string message)
        => new ProtocolErrorMessage(code, BoundFailureText(message)).Encode();

    internal static string BoundFailureText(string value, int limit = 4096)
    {
        if (value.Length <= limit) { return value; }
        // Do not split a UTF-16 surrogate pair at the truncation boundary.
        if (char.IsHighSurrogate(value[limit - 1])) { limit--; }
        const string marker = " [truncated]";
        return value[..limit] + marker;
    }

    internal static byte[] ErrorDiagnostic(string code, string message)
        => new ProtocolDiagnosticsMessage([new ProtocolDiagnostic(ProtocolDiagnosticSeverity.Error, code, BoundFailureText(message), null, null, 1)]).Encode();

    internal static string PrepareRefusal(DatabaseException refusal, string database, out byte[]? diagnostics)
    {
        // The runtime can put a server path in these two exceptions. The engine's own
        // sentences contain no paths, so keep them and remove only the file details.
        var details = DatabaseFailure.Walk(refusal)
            .Where(error => error is IOException or UnauthorizedAccessException)
            .Select(error => error.Message)
            .Where(text => !string.IsNullOrEmpty(text))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(text => text.Length)
            .ToArray();

        diagnostics = PrepareDiagnostics(refusal.Diagnostics, WithoutFileDetails);
        return WithoutFileDetails(refusal.Message);

        string WithoutFileDetails(string? message)
        {
            message ??= string.Empty;
            foreach (string detail in details)
            {
                message = message.Replace($" ({detail})", string.Empty, StringComparison.Ordinal)
                    .Replace($" {detail}", string.Empty, StringComparison.Ordinal)
                    .Replace(detail, string.Empty, StringComparison.Ordinal);
            }
            return string.IsNullOrWhiteSpace(message)
                ? string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.DatabaseOpenFailed, database, string.Empty).TrimEnd()
                : message;
        }
    }

    // The refusal of an authenticated caller that no principal of the database stands for. The peer
    // learns only that. The detail is for the server's event and names what a principal has to match.
    internal static string PrepareRefusal(ClaimsPrincipal caller, string database, string principal, out string detail, out byte[] diagnostics)
    {
        var subject = CallerClaims.FindSubject(caller);
        detail = string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.CallerWithoutPrincipalDetail,
            subject?.Value, subject?.Issuer, CallerClaims.FindGroups(caller).Count());
        string message = string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.CallerWithoutPrincipal, database, principal);
        diagnostics = ErrorDiagnostic("CK07107", message);
        return message;
    }

    // Prepare the complete bounded payload before any result or Error reaches the wire.
    internal static byte[]? PrepareDiagnostics(IReadOnlyList<Diagnostic> diagnostics, Func<string?, string>? prepareMessage = null)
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
            string? message = prepareMessage is null ? item.Message : prepareMessage(item.Message);
            if (message is not null) { message = BoundFailureText(message); }
            long entrySize = DiagnosticSize(item.Code, message);
            if (overflow || entries.Count == ProtocolDiagnosticsMessage.MaxEntryCount ||
                entrySize > ProtocolDiagnosticsMessage.MaxPayloadLength - size)
            {
                overflow = true;
                continue;
            }
            entries.Add(new ProtocolDiagnostic(
                item.Severity == DiagnosticSeverity.Warning ? ProtocolDiagnosticSeverity.Warning : ProtocolDiagnosticSeverity.Error,
                item.Code, message, item.Start, item.End, item.Line));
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
