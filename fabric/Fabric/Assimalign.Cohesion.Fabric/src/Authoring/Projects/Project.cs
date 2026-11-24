namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies a project by its path.
/// </summary>
public abstract class Project
{
    private protected Project(string path)
    {
        Path = path;
    }

    /// <summary>
    /// Gets the path to the project.
    /// </summary>
    public string Path { get; }
}
