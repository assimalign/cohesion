namespace Assimalign.Cohesion.Fabric.Internal.Serialization;

/// <summary>
/// A binding read from a serialized model: it carries the reference and the order and configures nothing.
/// </summary>
internal sealed class SerializedResourceBinding : ResourceBinding
{
    internal SerializedResourceBinding(IResource reference, ResourceBindingOrder order) : base(reference)
    {
        Order = order;
    }

    /// <inheritdoc />
    public override ResourceBindingOrder Order { get; }
}
