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
