using Assimalign.Cohesion.Fabric;

namespace BookStore.Foundation;

internal static class Resources
{
    internal static ResourceModel Build() => new ResourceModelBuilder(new TenantId("bookstore")).Build();
}
