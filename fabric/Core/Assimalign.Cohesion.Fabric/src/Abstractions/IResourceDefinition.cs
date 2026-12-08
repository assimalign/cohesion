using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

public interface IResourceDefinition
{
    /// <summary>
    ///  Gets the resource's desired state.
    /// </summary>
    IResource Resource { get; }

    /// <summary>
    /// Gets the IDs of resources in this manifest that must be applied first.
    /// </summary>
    IReadOnlyList<ResourceId> DependsOn { get; }

    /// <summary>
    /// Gets the properties a remote change may replace.
    /// </summary>
    IReadOnlyList<ResourceWritableProperty> Writable { get; }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="context"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    ValueTask ValidateAsync(
        ResourceValidationContext context, 
        CancellationToken cancellationToken = default);
}
