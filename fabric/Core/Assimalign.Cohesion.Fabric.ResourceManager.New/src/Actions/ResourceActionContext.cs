using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Actions;

/// <summary>
/// Supplies a detached resource to an action on a specific deployment revision.
/// </summary>
public sealed class ResourceActionContext
{
    /// <summary>
    /// Gets the target address.
    /// </summary>
    public required ResourceAddress Address { get; init; }

    /// <summary>
    /// Gets the checked revision.
    /// </summary>
    public required long Revision { get; init; }

    /// <summary>
    /// Gets a detached copy of the current resource.
    /// </summary>
    public required Resource Resource { get; init; }

    /// <summary>
    /// Gets the registered action name.
    /// </summary>
    public required ResourceName Action { get; init; }

    /// <summary>
    /// Gets the input document.
    /// </summary>
    public required JsonElement Input { get; init; }

    /// <summary>
    /// Gets the credential presented by the caller, when supplied.
    /// </summary>
    public string? Credential { get; init; }

    /// <summary>
    /// Gets or sets the callback result dispatched by the pipeline.
    /// </summary>
    public ResourceActionResult Result { get; set; }
}
