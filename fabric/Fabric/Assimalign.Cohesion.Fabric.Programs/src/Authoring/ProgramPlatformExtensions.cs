using System.ComponentModel;

using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Fabric.Programs;

/// <summary>Reads program facts needed by platform validation.</summary>
/// <remarks>Platform contracts import this namespace. AppHost declaration verbs use the Providers namespace.</remarks>
public static class ProgramPlatformExtensions
{
    extension(DeclarationContext context)
    {
        /// <summary>Gets the last instance range reported by the program or tier, if any.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public Scale? Scale => ProgramDeclarationContext.Find(context.Identity)?.Scale;
    }

    extension(BlockSite site)
    {
        /// <summary>Gets the defaults for the program or tier that owns the block.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public Predefined? Predefined => site.Data as Predefined;
    }

    extension(ResourceIdentity identity)
    {
        /// <summary>Gets the effective instance range of the declared program, if any.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public Scale? Scale => ProgramDeclarationContext.Find(identity)?.ResourceScale;
    }
}
