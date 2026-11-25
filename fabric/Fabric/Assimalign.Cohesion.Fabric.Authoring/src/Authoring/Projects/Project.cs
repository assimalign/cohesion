using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies a project by its path.
/// </summary>
public abstract class Project
{
    /// <summary>Initializes a project handle.</summary>
    /// <param name="path">The project path.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected Project(string path)
    {
        Path = path;
    }

    /// <summary>
    /// Gets the path to the project.
    /// </summary>
    public string Path { get; }
}
