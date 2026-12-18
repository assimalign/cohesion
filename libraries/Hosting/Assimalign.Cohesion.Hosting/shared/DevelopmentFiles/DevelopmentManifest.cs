using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

using static Assimalign.Cohesion.Hosting.Internal.DevelopmentFileFormat;

// Deviates from the repo RootNamespace rule per design decision: linked source keeps the
// Hosting namespace in every consumer (general-rules.md, Shared source).
namespace Assimalign.Cohesion.Hosting.Internal;

/// <summary>
/// The <c>manifest.json</c> of one development folder: which process wrote it, which host, and
/// which files beside it are complete.
/// </summary>
/// <remarks>
/// <para>
/// The publisher writes the manifest after every file it lists, and deletes it before them. A reader
/// trusts a file only when a manifest lists it and the manifest's process is still the same live
/// process (<see cref="DevelopmentDirectory.IsLive"/>).
/// </para>
/// <para>
/// Example:
/// <code>
/// {
///   "schema": 1,
///   "processId": 48213,
///   "processStartTime": "2026-12-17T13:50:02.1234567Z",
///   "application": "BookStore.Api",
///   "host": "web",
///   "environment": "Local",
///   "cohesionVersion": "11.0.0-preview.1",
///   "files": [ "web.json" ]
/// }
/// </code>
/// </para>
/// </remarks>
internal sealed record DevelopmentManifest(
    int ProcessId,
    DateTime ProcessStartTime,
    string Application,
    string Host,
    string[] Files,
    string? Environment = null,
    string? CohesionVersion = null)
{
    internal const string FileName = "manifest.json";
    internal const int MaxFiles = 16;
    private const int maxBytes = 64 * 1024;

    /// <summary>
    /// Writes the manifest as schema 1 JSON with <c>Utf8JsonWriter</c> (no reflection).
    /// </summary>
    internal byte[] Serialize()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteNumber("schema", 1);
        writer.WriteNumber("processId", ProcessId);
        writer.WriteString("processStartTime", ProcessStartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        writer.WriteString("application", Application);
        writer.WriteString("host", Host);
        if (Environment is not null)
        {
            writer.WriteString("environment", Environment);
        }
        if (CohesionVersion is not null)
        {
            writer.WriteString("cohesionVersion", CohesionVersion);
        }
        WriteStrings(writer, "files", Files);
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Reads <c>manifest.json</c> from <paramref name="folder"/>. Refuses a link, a file over
    /// 64 KiB, and on Unix a file that group or others can write.
    /// </summary>
    internal static bool TryRead(string folder, [NotNullWhen(true)] out DevelopmentManifest? manifest)
    {
        manifest = null;
        return DevelopmentDirectory.TryReadBytes(folder, FileName, maxBytes, out var bytes)
            && TryParse(bytes, out manifest);
    }

    /// <summary>
    /// Parses schema 1. Refuses invalid UTF-8, duplicate properties, an unknown schema, a
    /// non-UTC start time, more than <see cref="MaxFiles"/> files, a duplicate file name, and any
    /// name <see cref="DevelopmentFile.IsValidName"/> refuses. Unknown properties are ignored.
    /// </summary>
    internal static bool TryParse(ReadOnlyMemory<byte> utf8, [NotNullWhen(true)] out DevelopmentManifest? manifest)
    {
        manifest = null;
        if (!TryOpen(utf8, maxBytes, schema: 1, out var document)) { return false; }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (!TryInteger(root, "processId", out int processId) || processId <= 0
                || !TryString(root, "processStartTime", out string? time)
                || !DateTime.TryParseExact(time, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime start)
                || start.Kind != DateTimeKind.Utc
                || !TryString(root, "application", out string? application) || string.IsNullOrWhiteSpace(application)
                || !TryString(root, "host", out string? host) || string.IsNullOrWhiteSpace(host)
                || !TryString(root, "environment", out string? environment, optional: true)
                || !TryString(root, "cohesionVersion", out string? version, optional: true)
                || !TryStrings(root, "files", MaxFiles, out string[] files))
            {
                return false;
            }

            for (int i = 0; i < files.Length; i++)
            {
                if (!DevelopmentFile.IsValidName(files[i]) || Array.IndexOf(files, files[i], 0, i) >= 0)
                {
                    return false;
                }
            }
            manifest = new DevelopmentManifest(processId, start, application, host, files, environment, version);
            return true;
        }
    }

    /// <summary>
    /// Returns whether the manifest lists <paramref name="name"/>.
    /// </summary>
    internal bool Lists(string name)
    {
        return Array.IndexOf(Files, name) >= 0;
    }

    // A tool only consumes its own file. Changes to other entries need no redraw.
    internal bool HasSameContent(DevelopmentManifest other)
        => ProcessId == other.ProcessId && ProcessStartTime == other.ProcessStartTime
            && Application == other.Application && Host == other.Host
            && Environment == other.Environment && CohesionVersion == other.CohesionVersion;
}
