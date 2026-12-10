using Assimalign.Cohesion.Fabric.Internal.Serialization;
using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Serialization;

/// <summary>
/// Writes a resource model to a stream and reads it back.
/// </summary>
public abstract class ResourceModelSerializer
{
    private readonly ResourceModelSerializerOptions _options;

    protected ResourceModelSerializer(ResourceModelSerializerOptions options)
    {
        _options = options;
    }

    /// <summary>
    /// Gets the JSON model serializer.
    /// </summary>
    public static ResourceModelSerializer Default { get; } = new Internal.Serialization.DefaultJsonResourceModelSerializer();


    /// <summary>
    /// 
    /// </summary>
    /// <param name="model"></param>
    /// <param name="stream"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public virtual Task SerializeResourceModelAsync(
        ResourceModel model,
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        var context = new ResourceModelSerializerWriterContext(
            _options.Writer.Invoke(stream),
            _options.Converters);

        return SerializeResourceModelAsync(
            model,
            stream,
            new ResourceModelSerializerWriterContext(_options),
            cancellationToken);
    }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="model">The model to write.</param>
    /// <param name="stream">The stream to write to.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the model is written.</returns>
    protected virtual async Task SerializeResourceModelAsync(
        ResourceModel model,
        Stream stream,
        ResourceModelSerializerWriterContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(context);
        
        cancellationToken.ThrowIfCancellationRequested();

        var writer = context.Writer;

        writer.WriteStartObject();

        // Writes "applications" : "<application name>",
        writer.WritePropertyName(Field.Application);
        writer.WriteString(model.Application.Value);

        writer.WritePropertyName(Field.Definitions);
        writer.WriteStartArray();

        foreach (var definition in model.Definitions)
        {
            await SerializeResourceDefinitionAsync(
                definition,
                stream,
                context,
                cancellationToken);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="definition"></param>
    /// <param name="stream"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public virtual Task SerializeResourceDefinitionAsync(
        ResourceDefinition definition,
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        var context = new ResourceModelSerializerWriterContext(
            _options.Writer.Invoke(stream),
            _options.Converters);

        return SerializeResourceDefinitionAsync(
            definition,
            stream,
            context,
            cancellationToken);
    }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="definition"></param>
    /// <param name="stream"></param>
    /// <param name="context"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    protected virtual async Task SerializeResourceDefinitionAsync(
        ResourceDefinition definition,
        Stream stream,
        ResourceModelSerializerWriterContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(context);

        cancellationToken.ThrowIfCancellationRequested();

        using var writer = context.Writer(stream);

        writer.WriteStartObject();

        // Writes "applications" : "<application name>",
        writer.WritePropertyName(Field.Resource);

        await SerializeResourceAsync(
            definition.Resource,
            stream,
            context,
            cancellationToken);

        if (definition.DependsOn.Count > 0)
        {
            writer.WriteStartArray(Field.DependsOn);
            foreach (var dependency in definition.DependsOn)
            {
                writer.WriteString(dependency.Value);
            }
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="resource"></param>
    /// <param name="stream"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public virtual Task SerializeResourceAsync(
        Resource resource,
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        var context = new ResourceModelSerializerWriterContext(
            _options.Writer.Invoke(stream),
            _options.Converters);

        return SerializeResourceAsync(
            resource,
            stream,
            context,
            cancellationToken);
    }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="resource"></param>
    /// <param name="stream"></param>
    /// <param name="context"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    /// <exception cref="InvalidOperationException"></exception>
    protected virtual Task SerializeResourceAsync(
        Resource resource,
        Stream stream,
        ResourceModelSerializerWriterContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(context);

        cancellationToken.ThrowIfCancellationRequested();

        var writer = context.Writer;

        if (!context.TryGetConverter(resource.Category, out ResourceModelConverter? converter))
        {
            throw new InvalidOperationException($"No converter was registered for resource category: {resource.Category}");
        }

        converter.Write(resource, writer);

        return Task.CompletedTask;
    }



    /// <summary>
    /// 
    /// </summary>
    /// <param name="stream"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task<ResourceModel> DeserializeModelAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        var context = new ResourceModelSerializerReaderContext(
            _options.Reader.Invoke(stream), 
            _options.Converters);

        return DeserializeModelAsync(
            stream,
            context,
            cancellationToken);
    }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="stream"></param>
    /// <param name="context"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    protected virtual Task<ResourceModel> DeserializeModelAsync(
        Stream stream,
        ResourceModelSerializerReaderContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(context);

        ResourceModelReader reader = context.Reader;

        var applicationName = reader.ReadPropertyName();


        var applicationIdValue = reader.ReadString();

        foreach (var item in reader.ReadArray())
        {

        }
    }


    



    /// <summary>
    /// Reads a resource model.
    /// </summary>
    /// <param name="stream">The stream to read.</param>
    /// <param name="context">The resource types the model may contain.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The model. Its resources carry the bindings that were written, and no binding is configured again.</returns>
    protected virtual Task<IResourceModel> DeserializeResourceDefinitionAsync(
        Stream stream,
        ResourceModelSerializerReaderContext context,
        CancellationToken cancellationToken = default);


    public Task<IResource> DeserializeResourceAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);


        if ()
    }

    /// <summary>
    /// Reads one resource with the supplied converters and format.
    /// </summary>
    protected virtual Task<IResource> DeserializeResourceAsync(
        Stream stream,
        ResourceModelSerializerReaderContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(context);

        if (!context.TryGetConverter(resource.Category, out ResourceModelConverter? converter))
        {
            throw new InvalidOperationException($"No converter was registered for resource category: {resource.Category}");
        }

    }

    /// <summary>
    /// Writes one value in this serializer's format.
    /// </summary>
    /// <param name="write">Writes the value to the supplied writer.</param>
    /// <returns>The bytes of the value document.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="write"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The callback performs an invalid write operation.</exception>
    public abstract ReadOnlyMemory<byte> SerializeValue(Action<ResourceModelWriter> write);

    /// <summary>
    /// Reads one value and checks that all of its fields were consumed.
    /// </summary>
    /// <typeparam name="T">The type produced by the reader callback.</typeparam>
    /// <param name="document">The bytes of the value document.</param>
    /// <param name="read">Reads the value from the supplied reader.</param>
    /// <returns>The result of the reader callback.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="read"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The document is malformed or incomplete, or contains unread fields.</exception>
    public abstract T DeserializeValue<T>(ReadOnlyMemory<byte> document, Func<ResourceModelReader, T> read);




    internal static InvalidDataException Invalid(string format, params object?[] arguments)
    {
        return new(string.Format(CultureInfo.CurrentCulture, format, arguments));
    }





    private static class Field
    {
        public const string Application = "application";
        public const string Definitions = "definitions";
        public const string Id = "id";
        public const string DependsOn = "dependsOn";
        public const string Bindings = "bindings";
        public const string Metadata = "metadata";
        public const string Properties = "properties";
        public const string Resource = "resource";
        public const string Order = "order";
        public const string OwnerFirst = "ownerFirst";
    }
}
