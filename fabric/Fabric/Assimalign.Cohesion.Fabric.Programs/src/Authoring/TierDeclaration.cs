using System;
using System.ComponentModel;

using ErrorMessages = Assimalign.Cohesion.Fabric.Programs.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides the authoring base for a tier of a composite resource.
/// </summary>
public abstract class TierDeclaration
{
    private Size? _size;
    private TierHatch? _hatch;

    /// <summary>Sets the size selected from the environment's placement sizes.</summary>
    /// <exception cref="ArgumentException">The size is null.</exception>
    public Size Size { init => _size = Declared.NotNull(value, "Size"); }

    /// <summary>Sets the platform configuration of the tier.</summary>
    /// <exception cref="ArgumentException">The hatch is null.</exception>
    /// <exception cref="NotSupportedException">The getter is called.</exception>
    public TierHatch WorkloadHatch
    {
        [Obsolete(Written.Block, true)]
        get => throw Written.Never();
        init
        {
            Declared.NotNull(value, "WorkloadHatch")
                .SealBlocks(ErrorMessages.WorkloadHatchAlreadyAttached);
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
