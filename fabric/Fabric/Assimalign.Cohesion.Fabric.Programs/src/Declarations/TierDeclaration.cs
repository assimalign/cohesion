using System;
using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the authoring base for a tier of a composite resource.
/// </summary>
public abstract class TierDeclaration
{
    private Size? _size;
    private TierHatch? _hatch;

    /// <summary>Sets the size selected from the environment's placement sizes.</summary>
    /// <exception cref="FabricDeclarationException">The size is null.</exception>
    public Size Size { init => _size = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Size"); }

    /// <summary>Sets the platform configuration of the tier.</summary>
    /// <exception cref="FabricDeclarationException">The hatch is null.</exception>
    /// <exception cref="NotSupportedException">The getter is called.</exception>
    public TierHatch WorkloadHatch
    {
        [Obsolete(DeclarationObsoleteMessages.ObjectInitializer, true)]
        get => throw DeclarationObsoleteMessages.Never();
        init
        {
            FabricDeclarationException.ThrowIfNullDeclarationMember(value, "WorkloadHatch")
                .SealPlatformOptions(ErrorMessages.WorkloadHatchAlreadyAttached);
            _hatch = value;
        }
    }

    /// <summary>Gets the tier's explicit size, if one was supplied.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected Size? DeclaredSize => _size;

    /// <summary>Gets the tier's supplied workload hatch, if any.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected TierHatch? DeclaredHatch => _hatch;
}
