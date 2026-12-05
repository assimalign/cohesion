using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Reads program facts needed by platform validation.
/// </summary>
public static class ProgramPlatformExtensions
{
    /// <summary>
    /// Gets the last instance range reported by the program or tier, if any.
    /// </summary>
    /// <param name="context">The declaration reporting the instance range.</param>
    /// <returns>The reported instance range, when available.</returns>
    public static Scale? GetScale(this IFabricResourceDeclarationContext context)
        => ProgramDeclarationContext.Find(context.Identity)?.Scale;

    /// <summary>
    /// Gets the descriptor for the program or tier that owns the options.
    /// </summary>
    /// <param name="site">The context of the platform options.</param>
    /// <returns>The program or tier descriptor, when available.</returns>
    public static ProgramDescriptor? GetProgramDescriptor(this PlatformOptionsContext site) => site.Data as ProgramDescriptor;

    /// <summary>
    /// Gets the effective instance range of the declared program, if any.
    /// </summary>
    /// <param name="identity">The identity of the declared program.</param>
    /// <returns>The effective instance range, when available.</returns>
    public static Scale? GetScale(this ResourceIdentity identity)
        => ProgramDeclarationContext.Find(identity)?.ResourceScale;

    /// <summary>
    /// Gets the tier's explicit size, when supplied.
    /// </summary>
    /// <param name="tier">The tier declaration.</param>
    /// <returns>The selected size, when supplied.</returns>
    public static Size? GetDeclaredSize(TierDeclaration tier) => tier.DeclaredSize;

    /// <summary>
    /// Gets the tier's workload hatch, when supplied.
    /// </summary>
    /// <param name="tier">The tier declaration.</param>
    /// <returns>The supplied workload hatch, when available.</returns>
    public static TierHatch? GetDeclaredHatch(TierDeclaration tier) => tier.DeclaredHatch;
}
