namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Receives the program project specified on a declaring verb.
/// </summary>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
public interface IProgramDeclaration
{
    /// <summary>
    /// Records the program project selected by the declaring verb.
    /// </summary>
    /// <param name="project">The program project, if supplied.</param>
    void RunsProject(ProgramProject project);
}
