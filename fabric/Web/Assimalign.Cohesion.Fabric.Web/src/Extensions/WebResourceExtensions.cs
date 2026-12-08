using Assimalign.Cohesion.Fabric.Web;

// Deviates from the repo namespace rule per design decision: an area's resource extensions declare the model's
// namespace, so the members appear wherever the model is imported.
namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the Web resource category, its resource ID helper and the Web section of a model builder.
/// </summary>
public static partial class WebResourceExtensions
{
    extension(ResourceId)
    {
        /// <summary>
        /// Gets the resource ID of the Web application with the supplied name.
        /// </summary>
        /// <param name="name">The name of the Web application.</param>
        /// <returns>The resource ID in the <c>cohesion.web/app</c> category.</returns>
        public static ResourceId GetWebAppId(ResourceName name)
        {
            return new ResourceId(name, ResourceCategory.WebApp);
        }
    }

    extension(ResourceCategory)
    {
        /// <summary>
        /// Gets the category of Web applications.
        /// </summary>
        public static ResourceCategory WebApp => new("cohesion.web", "app");
    }

    /// <summary>
    /// Web extensions for <see cref="IResourceModelBuilder"/>.
    /// </summary>
    /// <param name="builder">The model builder.</param>
    extension(IResourceModelBuilder builder)
    {
        /// <summary>
        /// Gets the Web section for the application.
        /// </summary>
        public ProgramResourceBuilder<WebResource, WebResourceProperties> Web
        {
            get
            {
                return new(builder, (name, _) => new WebResource(name));
            }
        }
    }
}
