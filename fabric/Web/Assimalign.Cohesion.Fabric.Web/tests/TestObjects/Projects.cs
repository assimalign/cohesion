namespace Assimalign.Cohesion.Fabric.Web.Tests.TestObjects;

/// <summary>
/// Project types as the AppHost build is meant to generate them.
/// </summary>
internal static class Projects
{
    internal sealed class Storefront : IProgramProject<WebResource>
    {
        public static string Path => "../Storefront/Storefront.csproj";

        public static string? AssemblyName => "Storefront";
    }

    internal sealed class Orders : IProgramProject<WebResource>
    {
        public static string Path => "../Orders/Orders.csproj";
    }
}
