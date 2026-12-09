using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Serialization;

/// <summary>
/// Writes a resource model to a stream and reads it back.
/// </summary>
public abstract class ResourceModelSerializer
{
    /// <summary>
    /// Gets the JSON model serializer.
    /// </summary>
    public static ResourceModelSerializer Default { get; } = new Internal.Serialization.DefaultJsonResourceModelSerializer();

    /// <summary>
    /// Writes one resource document in this serializer's format.
    /// </summary>
    /// <param name="resource">The resource to write.</param>
    /// <returns>The bytes of the resource document.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">The resource cannot be written by this serializer.</exception>
    /// <exception cref="InvalidOperationException">The resource has a binding order this serializer cannot write.</exception>
    public abstract ReadOnlyMemory<byte> SerializeResource(IResource resource);

    /// <summary>
    /// Reads one resource document in the supplied application.
    /// </summary>
    /// <param name="application">The application that owns the resource.</param>
    /// <param name="document">The bytes of the resource document.</param>
    /// <param name="context">The registered resource types the serializer may read.</param>
    /// <returns>The resource. Each binding's target carries only its ID.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The document is malformed or incomplete, or its resource type cannot be read.</exception>
    public abstract IResource DeserializeResource(ApplicationId application, ReadOnlyMemory<byte> document,
        ResourceModelSerializerContext context);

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

    /// <summary>
    /// Reads a resource model.
    /// </summary>
    /// <param name="stream">The stream to read.</param>
    /// <param name="context">The resource types the model may contain.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The model. Its resources carry the bindings that were written, and no binding is configured again.</returns>
    public abstract Task<IResourceModel> DeserializeAsync(
        Stream stream,
        ResourceModelSerializerContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a resource model.
    /// </summary>
    /// <param name="model">The model to write.</param>
    /// <param name="stream">The stream to write to.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the model is written.</returns>
    public abstract Task SerializeAsync(
        IResourceModel model, 
        Stream stream,
        CancellationToken cancellationToken = default);
}
