using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Actions;

/// <summary>
/// 
/// </summary>
/// <param name="context"></param>
/// <param name="cancellationToken"></param>
/// <returns></returns>
public delegate Task<ResourceActionResult> ResourceActionCallback(
    ResourceActionContext context,
    CancellationToken cancellationToken = default);
