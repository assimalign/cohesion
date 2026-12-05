namespace Assimalign.Cohesion.Fabric.ResourceManager.Tests.TestObjects;

internal sealed class TestBinding : ResourceBinding
{
    internal TestBinding(IResource reference, ResourceBindingOrder order)
        : base(reference)
    {
        Order = order;
    }

    public override ResourceBindingOrder Order { get; }

    protected override void Configure(IResourceModelContext context)
    {
    }
}
