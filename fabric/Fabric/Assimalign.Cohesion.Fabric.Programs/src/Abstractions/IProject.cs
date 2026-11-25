namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies a program project for the resource type it builds.
/// </summary>
/// <typeparam name="TResource">The resource type returned by the section or produced by the project.</typeparam>
public interface IProject<TResource> where TResource : PhysicalResource
{
    /// <summary>
    /// Gets the path to the program project.
    /// </summary>
    static abstract string Path { get; }
}
