namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

/// <summary>
/// The permissions a caller needs for each resource manager operation, in the form <c>{namespace}/{type}/{operation}</c>.
/// </summary>
internal static class ResourceManagerPermissions
{
    /// <summary>
    /// The permission to deploy or delete a tenant or application model.
    /// </summary>
    internal const string Deploy = "cohesion.fabric/application/deploy";

    /// <summary>
    /// The permission to read a tenant or application deployment.
    /// </summary>
    internal const string ReadScope = "cohesion.fabric/application/read";

    /// <summary>
    /// Gets the permission to read a resource of a category.
    /// </summary>
    internal static string Read(ResourceCategory category) => $"{category.Value}/read";

    /// <summary>
    /// Gets the permission to change a resource of a category.
    /// </summary>
    internal static string Write(ResourceCategory category) => $"{category.Value}/write";

    /// <summary>
    /// Gets the permission to invoke an action on a resource of a category.
    /// </summary>
    internal static string Action(ResourceCategory category, string verb) => $"{category.Value}/actions/{verb}";
}
