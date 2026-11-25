using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Carries the path of a program project selected by a declaration.
/// </summary>
public sealed class ProgramProject : Project
{
    private ProgramProject(string path) : base(path)
    {
    }

    /// <summary>
    /// Creates a program project handle from the path supplied by the project type.
    /// </summary>
    /// <typeparam name="TProject">The project type that identifies the program to run.</typeparam>
    /// <typeparam name="TResource">The resource type returned by the section or produced by the project.</typeparam>
    /// <returns>The program project handle.</returns>
    /// <remarks>For packages implementing declaring verbs with a project type argument.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static ProgramProject Of<TProject, TResource>()
        where TProject : IProject<TResource>
        where TResource : PhysicalResource
        => new(TProject.Path);
}
