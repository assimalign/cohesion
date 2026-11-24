using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies an AppHost project that provides a local stand-in.
/// </summary>
public sealed class AppHostProject : Project
{
    private AppHostProject(string path) : base(path)
    {
    }

    /// <summary>
    /// Creates a handle for a referenced AppHost project from its generated path.
    /// </summary>
    /// <param name="path">The project path.</param>
    /// <returns>The AppHost project handle.</returns>
    /// <remarks>For the generated project catalog.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static AppHostProject Generated(string path) => new(path);
}
