namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies a program project for the resource type it builds.
/// </summary>
/// <typeparam name="TResource">The resource type returned by the section or produced by the project.</typeparam>
public interface IProgramProject<TResource> where TResource : ProgramResource
{
    /// <summary>
    /// Gets the path to the program project.
    /// </summary>
    static abstract string Path { get; }

    /// <summary>
    /// Gets the name of the program assembly, when known.
    /// </summary>
    static virtual string? AssemblyName => null;
}
