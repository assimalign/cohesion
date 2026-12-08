using Assimalign.Cohesion.Fabric.Web;
using System;
using System.Diagnostics;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the Web resource category.
/// </summary>
public static class WebResourceExtensions
{
    extension(ResourceId)
    {
        /// <summary>
        /// Generates am Identity ResourceId
        /// </summary>
        /// <param name="name">The name of the identity</param>
        /// <returns></returns>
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
    /// Web extensions for <see cref="IResourceModelBuilder "/>
    /// </summary>
    /// <param name="builder"></param>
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
