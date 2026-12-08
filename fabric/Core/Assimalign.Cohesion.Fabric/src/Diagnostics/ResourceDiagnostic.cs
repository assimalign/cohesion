namespace Assimalign.Cohesion.Fabric.Diagnostics;

/// <summary>
/// A finding about a resource: an error that stops it, or a warning that does not.
/// </summary>
/// <param name="Severity">Whether the finding is an error or a warning.</param>
/// <param name="Code">The stable code that names the finding.</param>
/// <param name="Message">The message for a person to read.</param>
/// <param name="Path">The path of the property inside the resource, or <see langword="null"/> when the finding is about the
/// resource as a whole.</param>
public sealed record class ResourceDiagnostic(
    ResourceDiagnosticSeverity Severity, 
    string Code,
    string Message,
    string? Path = null)
{
    /// <summary>
    /// Gets the ID of the resource the diagnostic is about.
    /// </summary>
    /// <remarks>
    /// A definition leaves it unset because it reports about its own resource. Whoever runs the validation sets it.
    /// </remarks>
    public ResourceId? Resource { get; init; }
}
