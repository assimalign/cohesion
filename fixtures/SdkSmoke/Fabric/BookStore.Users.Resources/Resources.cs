using Assimalign.Cohesion.Fabric;

namespace BookStore.Users;

internal static class Resources
{
    internal static ResourceModel Build()
    {
        var scope = new ApplicationId(new TenantId("bookstore"), "users");
        var builder = new ResourceModelBuilder(scope);
        builder.Web.AddProject<Projects.BookStore_Users_Service>("users-api", static (_, _) => { });
        return builder.Build();
    }
}
