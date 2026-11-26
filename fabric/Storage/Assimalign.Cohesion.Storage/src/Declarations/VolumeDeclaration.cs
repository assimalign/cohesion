using Assimalign.Cohesion.Storage.ResourceModel;
using Assimalign.Cohesion.Fabric;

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
    /// <exception cref="FabricDeclarationException">The capacity is null.</exception>
    /// <exception cref="System.InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public required ByteSize Size
    {
        set
        {
            Wrote();
            _size = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Size");
        }
    }

    /// <summary>Sets how workloads may mount the volume.</summary>
    /// <exception cref="System.InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public VolumeAccessMode AccessMode
    {
        set
        {
            Wrote();
            _accessMode = value;
        }
    }

    /// <summary>Sets what happens to the volume when it is no longer needed.</summary>
    /// <exception cref="System.InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public VolumeReclaim Reclaim
    {
        set
        {
            Wrote();
            _reclaim = value;
        }
    }

    /// <summary>Records the volume's access mode, capacity and reclaim policy.</summary>
    /// <param name="context">The context for the volume.</param>
    protected override void OnDeclare(IResourceDeclarationContext context)
    {
        context.Tag("accessMode", _accessMode.ToString());
        context.Fact($"{_size}, {_accessMode}, reclaim {_reclaim}");
    }
}
