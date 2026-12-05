using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Serialization;

/// <summary>
/// 
/// </summary>
public abstract class ResourceModelSerializer
{
    /// <summary>
    /// 
    /// </summary>
    /// <param name="stream"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public abstract Task<IResourceModel> DeserializeAsync(
        Stream stream,
        ResourceModelSerializerContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 
    /// </summary>
    /// <param name="model"></param>
    /// <param name="stream"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public abstract Task SerializeAsync(
        IResourceModel model, 
        Stream stream,
        ResourceModelSerializerContext context,
        CancellationToken cancellationToken = default);
}
