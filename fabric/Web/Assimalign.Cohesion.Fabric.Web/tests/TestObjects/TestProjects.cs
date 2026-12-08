namespace Assimalign.Cohesion.Fabric.Web.Tests.TestObjects;

/// <summary>
/// Hand-written project types in the shape the build generates under <c>Projects</c>, for tests that need a
/// path or an assembly name of their own.
/// </summary>
internal static class TestProjects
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
