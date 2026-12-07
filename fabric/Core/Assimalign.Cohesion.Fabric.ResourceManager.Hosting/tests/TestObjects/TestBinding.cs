namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class TestBinding : ResourceBinding
{
    internal TestBinding(IResource reference) : base(reference)
    {
    }

    public override ResourceBindingOrder Order => ResourceBindingOrder.ReferenceFirst;

    protected override void Configure(IResourceModelContext context)
    {
    }
}
