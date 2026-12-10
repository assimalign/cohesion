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
/// Reads and writes resource documents with JSON as the default format.
/// </summary>
internal sealed class DefaultJsonResourceModelSerializer : ResourceModelSerializer
{
    internal DefaultJsonResourceModelSerializer() : base(new ResourceModelSerializerOptions()) { }

    public override ReadOnlyMemory<byte> SerializeResourceAsync(IResource resource, ResourceModelSerializerReaderContext context)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(context);

        using var stream = new MemoryStream();
        using (var writer = context.Writer(stream))
        {
            ResourceModelEnvelope.WriteResource(resource, writer, context);
        }
        return stream.ToArray();
    }

    public override IResource DeserializeResourceAsync(ApplicationId application, ReadOnlyMemory<byte> document,
        ResourceModelSerializerReaderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var stream = new MemoryStream(document.ToArray(), writable: false);
        return ReadDocument(stream, context, reader => ResourceModelEnvelope.ReadResource(application, reader, context));
    }

    public override ReadOnlyMemory<byte> SerializeValue(Action<ResourceModelWriter> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new JsonResourceModelWriter(new Utf8JsonWriter(buffer)))
        {
            write(writer);
        }
        return buffer.WrittenMemory;
    }

    public override T DeserializeValue<T>(ReadOnlyMemory<byte> document, Func<ResourceModelReader, T> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        try
        {
            using var parsed = JsonDocument.Parse(document, JsonResourceModelReader.DocumentOptions);
            using var reader = new JsonResourceModelReader(parsed.RootElement, "$");
            var value = read(reader);
            reader.Verify();
            return value;
        }
        catch (JsonException exception)
        {
            throw InvalidJson(exception);
        }
    }

    public override Task<IResourceModel> DeserializeResourceModelAsync(Stream stream, ResourceModelSerializerReaderContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IResourceModel>(ReadDocument(stream, context, reader => ResourceModelEnvelope.Read(reader, context)));
    }

    private static T ReadDocument<T>(Stream stream, ResourceModelSerializerReaderContext context, Func<ResourceModelReader, T> read)
    {
        try
        {
            using var reader = context.Reader(stream);
            return read(reader);
        }
        catch (JsonException exception)
        {
            throw InvalidJson(exception);
        }
    }

    private static InvalidDataException InvalidJson(JsonException exception)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelJsonInvalid, exception.Message), exception);
}
