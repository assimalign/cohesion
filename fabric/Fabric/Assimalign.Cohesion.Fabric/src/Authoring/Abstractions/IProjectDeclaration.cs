using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Receives the program project specified on a declaring verb.
/// </summary>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IProjectDeclaration
{
    /// <summary>
    /// Records the program project selected by the declaring verb.
    /// </summary>
    /// <param name="project">The program project, if supplied.</param>
    void RunsProject(ProgramProject project);
}
