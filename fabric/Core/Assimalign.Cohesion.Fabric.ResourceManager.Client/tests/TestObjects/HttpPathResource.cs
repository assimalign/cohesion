using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Client.Tests.TestObjects;

internal sealed class HttpPathResource : Resource, IResourceReadable<HttpPathResource>
{
    internal HttpPathResource(ResourceName name, ResourceCategory? category = null)
    {
        Name = name;
        Category = category ?? PathCategory;
    }

    internal static ResourceCategory PathCategory { get; } = new("path-tests%é雪", "item");

    public override ResourceCategory Category { get; }

    public override ResourceName Name { get; }

    static ResourceCategory IResourceReadable<HttpPathResource>.Category => PathCategory;

    static HttpPathResource IResourceReadable<HttpPathResource>.Read(ResourceAddress address, ResourceModelReader reader)
        => new(address.Resource.Name, address.Resource.Category);

    protected override void WriteProperties(ResourceModelWriter writer)
    {
    }
}
