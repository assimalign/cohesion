using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A resource of a model, together with the resources it must be applied after, the properties a remote
/// change may replace, and the rules that validate it.
/// </summary>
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
    /// Runs the resource's rules and reports each violation as a diagnostic.
    /// </summary>
    /// <param name="context">The context that collects the diagnostics.</param>
    /// <param name="cancellationToken">A token that cancels the validation.</param>
    /// <returns>A task that completes when every rule has run.</returns>
    ValueTask ValidateAsync(
        ResourceValidationContext context, 
        CancellationToken cancellationToken = default);
}
