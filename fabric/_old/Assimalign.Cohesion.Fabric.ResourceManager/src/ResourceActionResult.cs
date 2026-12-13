namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// The output from a resource action.
/// </summary>
public sealed class ResourceActionResult
{
    /// <summary>
    /// Creates the result of an action invocation.
    /// </summary>
    /// <param name="output">The output of the action, when supplied.</param>
    public ResourceActionResult(object? output = null)
    {
        Output = output;
    }

    /// <summary>
    /// Gets the output of the action, when supplied.
    /// </summary>
    public object? Output { get; }
}
