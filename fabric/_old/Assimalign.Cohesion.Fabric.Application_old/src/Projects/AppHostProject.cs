using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies an AppHost project that provides a local stand-in.
/// </summary>
// Deviates from the repo interface-first rule per design decision: generated catalogs derive from this path-carrying base.
public abstract class AppHostProject : Project
{
    /// <summary>Initializes the AppHost project handle.</summary>
    /// <param name="path">The project path.</param>
    protected AppHostProject(string path) : base(path)
    {
    }
}
