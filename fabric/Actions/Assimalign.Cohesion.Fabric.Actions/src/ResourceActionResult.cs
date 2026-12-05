using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Actions;

/// <summary>
/// The output and proposed spec changes from a resource action.
/// </summary>
public sealed class ResourceActionResult
{
    /// <summary>
    /// Creates the result of an action invocation.
    /// </summary>
    /// <param name="specChanges">The spec changes proposed for ResourceManager to commit.</param>
    /// <param name="output">The output of the action, when supplied.</param>
    public ResourceActionResult(IReadOnlyList<ResourceSpecChange> specChanges, object? output = null)
    {
        ArgumentNullException.ThrowIfNull(specChanges);

        ResourceSpecChange[] changes = [.. specChanges];
        foreach (var change in changes)
        {
            ArgumentNullException.ThrowIfNull(change, nameof(specChanges));
            ArgumentException.ThrowIfNullOrWhiteSpace(change.Path, nameof(specChanges));
        }

        SpecChanges = Array.AsReadOnly(changes);
        Output = output;
    }

    /// <summary>
    /// Gets the proposed spec changes.
    /// </summary>
    public IReadOnlyList<ResourceSpecChange> SpecChanges { get; }

    /// <summary>
    /// Gets the output of the action, when supplied.
    /// </summary>
    public object? Output { get; }
}
