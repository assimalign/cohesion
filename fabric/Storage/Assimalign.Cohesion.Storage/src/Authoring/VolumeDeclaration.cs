namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares the capacity, access mode and reclaim policy of a volume.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class VolumeDeclaration : ResourceDeclaration
{
    private ByteSize? _size;
    private VolumeAccessMode _accessMode;
    private VolumeReclaim _reclaim;

    /// <summary>Sets the required storage capacity.</summary>
    public required ByteSize Size
    {
        set
        {
            Wrote();
            _size = Declared.NotNull(value, "Size");
        }
    }

    /// <summary>Sets how workloads may mount the volume.</summary>
    public VolumeAccessMode AccessMode
    {
        set
        {
            Wrote();
            _accessMode = value;
        }
    }

    /// <summary>Sets what happens to the volume when it is no longer needed.</summary>
    public VolumeReclaim Reclaim
    {
        set
        {
            Wrote();
            _reclaim = value;
        }
    }

    protected override void OnDeclare(DeclarationContext context)
    {
        context.Tag("accessMode", _accessMode.ToString());
        context.Fact($"{_size}, {_accessMode}, reclaim {_reclaim}");
    }
}
