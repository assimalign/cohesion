using System.ComponentModel;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Reads program facts needed by platform validation.</summary>
public static class ProgramPlatformExtensions
{
    /// <summary>Gets the last instance range reported by the program or tier, if any.</summary>
    /// <param name="context">The declaration reporting the instance range.</param>
    /// <returns>The reported instance range, when available.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static Scale? GetScale(this IResourceDeclarationContext context)
        => ProgramDeclarationContext.Find(context.Identity)?.Scale;

    /// <summary>Gets the defaults for the program or tier that owns the block.</summary>
    /// <param name="site">The attachment site of the block.</param>
    /// <returns>The program or tier defaults, when available.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static Predefined? GetPredefined(this BlockSite site) => site.Data as Predefined;

    /// <summary>Gets the effective instance range of the declared program, if any.</summary>
    /// <param name="identity">The identity of the declared program.</param>
    /// <returns>The effective instance range, when available.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static Scale? GetScale(this ResourceIdentity identity)
        => ProgramDeclarationContext.Find(identity)?.ResourceScale;
}
