// The compiling assembly supplies HttpMessages.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Internal;

internal static class ResourceManagerHttpProtocol
{
    internal const string ApplicationsRoute = "/tenants/{tenant}/applications";
    internal const string ApplicationRoute = ApplicationsRoute + "/{application}";
    internal const string ResourceRoute = ApplicationRoute + "/providers/{namespace}/{type}/resources/{name}";
    internal const string ActionRoute = ResourceRoute + "/actions/{verb}";
    internal const string InvalidDocument = "invalidDocument";
    internal const string RevisionConflict = "revisionConflict";
    internal const string Refused = "refused";
    internal const string DeploymentMissing = "deploymentMissing";
    internal const string AccessDenied = "accessDenied";
    internal const string Argument = "argument";

    internal static string ApplicationsPath(TenantId tenant) => $"{EncodePath(tenant.Value)}/applications";

    internal static string ApplicationPath(ApplicationId application) => EncodePath(application.Value);

    internal static string ResourcePath(ResourceAddress address) => EncodePath(address.Value);

    internal static string ActionPath(ResourceAddress address, string verb)
        => $"{ResourcePath(address)}/actions/{EncodeSegment(verb, isVerb: true)}";

    private static string EncodePath(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return "/" + string.Join('/', value.Split('/').Select(static segment => EncodeSegment(segment)));
    }

    private static string EncodeSegment(string value, bool isVerb = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value is "." or "..")
        {
            throw new ArgumentException(HttpMessages.HttpPathInvalid, nameof(value));
        }
        if (value.AsSpan().ContainsAny("\0#?") || (isVerb && value.Contains('/')))
        {
            throw new ArgumentException(HttpMessages.HttpPathCharactersInvalid, nameof(value));
        }
        return Uri.EscapeDataString(value);
    }

    internal static async ValueTask<T> ReadAsync<T>(Stream stream, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        try
        {
            return await JsonSerializer.DeserializeAsync(stream, type, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException(HttpMessages.HttpDocumentEmpty);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(HttpMessages.HttpDocumentMalformed, exception);
        }
    }

    internal static async Task<JsonElement> WriteResourceAsync(Resource resource, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceAsync(stream, resource, cancellationToken).ConfigureAwait(false);
        return ParseElement(stream.ToArray());
    }

    internal static async Task<Resource> ReadResourceAsync(ApplicationId application, JsonElement element, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(DocumentBytes(element).ToArray());
        var resource = await ResourceModelSerializer.Default.DeserializeResourceAsync<Resource>(stream, cancellationToken).ConfigureAwait(false);
        resource.RefreshProperties(new ResourceAddress(application, resource.Id));
        return resource;
    }

    internal static ReadOnlyMemory<byte> DocumentBytes(JsonElement element) => Encoding.UTF8.GetBytes(element.GetRawText());

    internal static JsonElement WriteChangeValue(ResourcePatchOptions options, ResourceCategory category, string name, object? value)
    {
        if (!string.IsNullOrWhiteSpace(name) &&
            options.TryGetContract(category, out var contract) && contract.TryGetProperty(name, out var field) &&
            (value is null ? field.AllowsNull : field.ValueType.IsInstanceOfType(value)))
        {
            return WriteDocument(writer => field.WriteValue(value, writer));
        }
        return WriteValue(value);
    }

    internal static JsonElement WriteValue(object? value)
    {
        if (value is JsonElement element)
        {
            return element;
        }

        if (value is null)
        {
            return WriteDocument(static writer => writer.WriteNullValue());
        }

        if (value is IReadOnlyDictionary<string, object?> fields)
        {
            return WriteDocument(writer =>
            {
                writer.WriteStartObject();
                foreach (var (name, item) in fields)
                {
                    writer.WritePropertyName(name);
                    WriteValue(item).WriteTo(writer);
                }
                writer.WriteEndObject();
            });
        }

        if (value is IEnumerable<object?> items)
        {
            return WriteDocument(writer =>
            {
                writer.WriteStartArray();
                foreach (var item in items)
                {
                    WriteValue(item).WriteTo(writer);
                }
                writer.WriteEndArray();
            });
        }

        var type = ResourceManagerHttpJson.Default.GetTypeInfo(value.GetType());
        return type is null
            ? throw new ArgumentException(HttpMessages.HttpValueWriterMissing)
            : JsonSerializer.SerializeToElement(value, type);
    }

    internal static object? ReadValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var integer) ? (object)integer : value.GetDouble(),
        JsonValueKind.Array => value.EnumerateArray().Select(ReadValue).ToArray(),
        JsonValueKind.Object => value.EnumerateObject().ToDictionary(static field => field.Name,
            static field => ReadValue(field.Value), StringComparer.Ordinal),
        _ => throw new InvalidDataException(HttpMessages.HttpValueMissing)
    };

    internal static JsonElement WriteDocument(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }
        return ParseElement(buffer.WrittenMemory);
    }

    private static JsonElement ParseElement(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.Clone();
    }
}
