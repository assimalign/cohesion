namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// Provides Web declarations on a Fabric application builder.
/// </summary>
public static class WebApplicationExtensions
{
    extension(IResourceModelBuilder builder)
    {
        /// <summary>
        /// Gets the Web section for the application.
        /// </summary>
        public WebApplicationSection Web => new(builder);
    }
}
