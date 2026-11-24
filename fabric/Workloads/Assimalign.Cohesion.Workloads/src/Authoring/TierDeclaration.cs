using System;
using System.ComponentModel;

using Assimalign.Cohesion.Workloads;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides the authoring base for a tier of a composite resource.
/// </summary>
public abstract class TierDeclaration
{
    private Size? _size;
    private TierHatch? _hatch;

    /// <summary>Sets the size selected from the environment's placement sizes.</summary>
    public Size Size { init => _size = Declared.NotNull(value, "Size"); }

    /// <summary>Sets the platform configuration of the tier.</summary>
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

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected Size? DeclaredSize => _size;

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected TierHatch? DeclaredHatch => _hatch;
}
