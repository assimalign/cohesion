using System;
using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Unicode;

// Deviates from the repo RootNamespace rule per design decision: linked source keeps the
// Database.Hosting namespace in the IDE Database tool (general-rules.md, Shared source).
namespace Assimalign.Cohesion.Database.Hosting.Internal;

internal sealed record ConnectionResource(string Kind, string Engine, string Model, string[] Endpoints, string[] Databases);

internal sealed record ConnectionFile(
    int ProcessId,
    DateTime ProcessStartTime,
    string Application,
    ConnectionResource[] Resources,
    string? Environment = null,
    string? CohesionVersion = null,
    string? ProjectPath = null)
{
    private const int maxBytes = 64 * 1024;
    private const int maxStringLength = 512;

    internal static string? DefaultDirectory
    {
        get
        {
            string profile = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
            return profile.Length == 0 ? null : Path.Combine(profile, ".cohesion", "run");
        }
    }

    internal string FileName => GetFileName(ProcessId, Application, 0);

    internal static string GetFileName(int processId, string application, long sequence)
    {
        Span<char> name = stackalloc char[Math.Min(application.Length, 64)];
        for (int i = 0; i < name.Length; i++)
        {
            char c = application[i];
            name[i] = char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_';
        }
        return sequence == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{processId}-{name}.json")
            : string.Create(CultureInfo.InvariantCulture, $"{processId}-{name}.{sequence}.json");
    }

    // A temporary file may be incomplete, so the sweep needs only its leading PID.
    internal static bool TryGetProcessId(string fileName, out int processId)
    {
        processId = 0;
        int digits = fileName.AsSpan().IndexOfAnyExceptInRange('0', '9');
        return digits > 0
            && (fileName.EndsWith(".tmp", StringComparison.Ordinal)
                || fileName[digits] == '-' && fileName.EndsWith(".json", StringComparison.Ordinal))
            && int.TryParse(fileName.AsSpan(0, digits), NumberStyles.None, CultureInfo.InvariantCulture, out processId)
            && processId > 0;
    }

    internal static bool IsLive(int processId, DateTime? processStartTime = null)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            // Linux derives process start times from boot time. Separate processes can
            // observe slightly different values even for the same process.
            return processStartTime is null
                || (process.StartTime.ToUniversalTime() - processStartTime.Value).Duration() <= TimeSpan.FromSeconds(2);
        }
        catch (ArgumentException)
        {
            return false; // No such PID.
        }
        catch (InvalidOperationException)
        {
            return false; // The process exited between lookup and reading StartTime.
        }
        catch (Exception exception) when (exception is Win32Exception or UnauthorizedAccessException or IOException or NotSupportedException)
        {
            // An inaccessible process may still own the file. Never delete on uncertainty.
            return true;
        }
    }

    internal byte[] Serialize()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteNumber("schema", 1);
        writer.WriteNumber("processId", ProcessId);
        writer.WriteString("processStartTime", ProcessStartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        writer.WriteString("application", Application);
        if (Environment is not null)
        {
            writer.WriteString("environment", Environment);
        }
        if (CohesionVersion is not null)
        {
            writer.WriteString("cohesionVersion", CohesionVersion);
        }
        if (ProjectPath is not null)
        {
            writer.WriteString("projectPath", ProjectPath);
        }
        writer.WriteStartArray("resources");
        foreach (ConnectionResource resource in Resources)
        {
            writer.WriteStartObject();
            writer.WriteString("kind", resource.Kind);
            writer.WriteString("engine", resource.Engine);
            writer.WriteString("model", resource.Model);
            WriteStrings(writer, "endpoints", resource.Endpoints);
            WriteStrings(writer, "databases", resource.Databases);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteStrings(Utf8JsonWriter writer, string name, string[] values)
    {
        writer.WriteStartArray(name);
        foreach (string value in values)
        {
            writer.WriteStringValue(value);
        }
        writer.WriteEndArray();
    }

    // Bound the read itself, even if the path is replaced between the stat and the open.
    // Callers decide whether to report I/O failures or retry on the next scan.
    internal static bool TryRead(string path, [NotNullWhen(true)] out ConnectionFile? file, bool requirePrivateWrite = false)
    {
        file = null;
        var info = new FileInfo(path);
        if (info.LinkTarget is not null || info.Length is <= 0 or > maxBytes)
        {
            return false;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (requirePrivateWrite && !OperatingSystem.IsWindows()
            && (File.GetUnixFileMode(stream.SafeFileHandle) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
        {
            return false;
        }

        long length = stream.Length;
        if (length is <= 0 or > maxBytes)
        {
            return false;
        }

        byte[] bytes = new byte[length];
        return stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) == bytes.Length
            && stream.ReadByte() == -1 && TryParse(bytes, out file);
    }

    internal static bool TryParse(ReadOnlyMemory<byte> utf8, [NotNullWhen(true)] out ConnectionFile? file)
    {
        file = null;
        if (utf8.Length > maxBytes || !Utf8.IsValid(utf8.Span))
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(utf8, new JsonDocumentOptions { AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryInteger(root, "schema", out int schema) || schema != 1
                || !TryInteger(root, "processId", out int processId) || processId <= 0
                || !TryString(root, "processStartTime", out string? time)
                || !DateTime.TryParseExact(time, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime start)
                || start.Kind != DateTimeKind.Utc
                || !TryString(root, "application", out string? application) || string.IsNullOrWhiteSpace(application)
                || !TryString(root, "environment", out string? environment, optional: true)
                || !TryString(root, "cohesionVersion", out string? version, optional: true)
                || !TryString(root, "projectPath", out string? projectPath, optional: true)
                || !TryArray(root, "resources", 64, out JsonElement items))
            {
                return false;
            }

            var resources = new ConnectionResource[items.GetArrayLength()];
            int index = 0;
            foreach (JsonElement item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !TryString(item, "kind", out string? kind))
                {
                    return false;
                }
                if (kind != "database")
                {
                    // Other areas define their own resource fields within the same document.
                    continue;
                }

                if (!TryString(item, "engine", out string? engine) || string.IsNullOrWhiteSpace(engine)
                    || !TryString(item, "model", out string? model) || string.IsNullOrEmpty(model)
                    || !TryStrings(item, "endpoints", 16, out string[] endpoints)
                    || !TryStrings(item, "databases", 256, out string[] databases)
                    || Array.Exists(databases, string.IsNullOrWhiteSpace))
                {
                    return false;
                }
                resources[index++] = new ConnectionResource(kind, engine, model, endpoints, databases);
            }

            Array.Resize(ref resources, index);
            file = new ConnectionFile(processId, start, application, resources, environment, version, projectPath);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            // GetString rejects unpaired surrogate escapes when decoding a JSON string.
            return false;
        }
    }

    private static bool TryInteger(JsonElement parent, string name, out int value)
    {
        value = 0;
        return parent.TryGetProperty(name, out JsonElement item)
            && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out value);
    }

    private static bool TryString(JsonElement parent, string name, out string? value, bool optional = false)
    {
        value = null;
        if (!parent.TryGetProperty(name, out JsonElement item))
        {
            return optional;
        }

        value = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        return value is { Length: <= maxStringLength };
    }

    private static bool TryArray(JsonElement parent, string name, int limit, out JsonElement items)
        => parent.TryGetProperty(name, out items) && items.ValueKind == JsonValueKind.Array && items.GetArrayLength() <= limit;

    private static bool TryStrings(JsonElement parent, string name, int limit, out string[] values)
    {
        values = [];
        if (!TryArray(parent, name, limit, out JsonElement items))
        {
            return false;
        }

        values = new string[items.GetArrayLength()];
        int index = 0;
        foreach (JsonElement item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: <= maxStringLength } text)
            {
                return false;
            }
            values[index++] = text;
        }
        return true;
    }

    // Compare decoded fields so formatting and unknown properties cannot invalidate a workspace.
    internal bool HasSameContent(ConnectionFile other)
    {
        if (ProcessId != other.ProcessId || ProcessStartTime != other.ProcessStartTime || Application != other.Application
            || Environment != other.Environment || CohesionVersion != other.CohesionVersion || ProjectPath != other.ProjectPath
            || Resources.Length != other.Resources.Length)
        {
            return false;
        }

        for (int i = 0; i < Resources.Length; i++)
        {
            ConnectionResource left = Resources[i];
            ConnectionResource right = other.Resources[i];
            if (left.Kind != right.Kind || left.Engine != right.Engine || left.Model != right.Model
                || !left.Endpoints.AsSpan().SequenceEqual(right.Endpoints) || !left.Databases.AsSpan().SequenceEqual(right.Databases))
            {
                return false;
            }
        }
        return true;
    }
}
