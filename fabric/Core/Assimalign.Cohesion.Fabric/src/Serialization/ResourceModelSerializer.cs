using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Serialization;

using Assimalign.Cohesion.Fabric.Internal.Serialization;

/// <summary>
/// Writes typed resource models and standalone resources to streams and reads them back.
/// </summary>
public abstract class ResourceModelSerializer
{
    /// <summary>
    /// Gets the default JSON model serializer.
    /// </summary>
    public static ResourceModelSerializer Default { get; } = new ResourceModelJsonSerializer();

    /// <summary>
    /// Writes a tenant or application manifest to the stream.
    /// </summary>
    public abstract Task SerializeResourceModelAsync(Stream stream, ResourceModel model, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a standalone resource to the stream.
    /// </summary>
    public abstract Task SerializeResourceAsync<TResource>(Stream stream, TResource resource, CancellationToken cancellationToken = default)
        where TResource : Resource;

    /// <summary>
    /// Reads a tenant or application manifest and its typed resources.
    /// </summary>
    public abstract Task<ResourceModel> DeserializeResourceModelAsync(Stream stream, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one resource of the requested type from the stream.
    /// </summary>
    public abstract Task<TResource> DeserializeResourceAsync<TResource>(Stream stream, CancellationToken cancellationToken = default)
        where TResource : Resource;
}
