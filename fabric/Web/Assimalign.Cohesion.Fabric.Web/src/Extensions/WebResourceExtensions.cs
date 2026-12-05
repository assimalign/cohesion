namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the Web resource category.
/// </summary>
public static class WebResourceExtensions
{
    extension(ResourceCategory)
    {
        /// <summary>
        /// Gets the category of Web applications.
        /// </summary>
        public static ResourceCategory WebApp => new("cohesion.web", "app");
    }
}
