using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Internal.Serialization;

/// <summary>
/// Writes and reads a resource model as JSON, through the JSON resource model writer and reader.
/// </summary>
internal sealed class DefaultJsonResourceModelSerializer : ResourceModelSerializer
{
    private static readonly JsonDocumentOptions _documentOptions = new() { AllowDuplicateProperties = false };

    public override ReadOnlyMemory<byte> SerializeResource(IResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return SerializeValue(writer => ResourceModelEnvelope.WriteResource(resource, writer));
    }

    public override IResource DeserializeResource(ApplicationId application, ReadOnlyMemory<byte> document,
        ResourceModelSerializerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return DeserializeValue(document, reader => ResourceModelEnvelope.ReadResource(application, reader, context));
    }

    public override ReadOnlyMemory<byte> SerializeValue(Action<ResourceModelWriter> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(new JsonResourceModelWriter(writer));
        }
        return buffer.WrittenMemory;
    }

    public override T DeserializeValue<T>(ReadOnlyMemory<byte> document, Func<ResourceModelReader, T> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        try
        {
            using var parsed = JsonDocument.Parse(document, _documentOptions);
            var reader = new JsonResourceModelReader(parsed.RootElement, "$");
            var value = read(reader);
            reader.Verify();
            return value;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelJsonInvalid, exception.Message), exception);
        }
    }

    public override async Task<IResourceModel> DeserializeAsync(
        Stream stream,
        ResourceModelSerializerContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(context);
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(stream, _documentOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelJsonInvalid, exception.Message), exception);
        }
        using (document)
        {
            return ResourceModelEnvelope.Read(new JsonResourceModelReader(document.RootElement, "$"), context);
        }
    }

    public override async Task SerializeAsync(
        IResourceModel model,
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(stream);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            ResourceModelEnvelope.Write(model, new JsonResourceModelWriter(writer));
        }
        await stream.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
    }
}
