using Assimalign.Cohesion.Fabric.Actions;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// Defines the actions that can be exposed for a Web resource.
/// </summary>
public static class WebResourceActions
{
    /// <summary>
    /// The spec path for the list of allowed origins.
    /// </summary>
    public const string CorsAllowedOriginsPath = "spec.cors.allowedOrigins";

    /// <summary>
    /// Gets the action that replaces the resource's allowed origins.
    /// </summary>
    public static ResourceActionDefinition SetCors { get; } = new("set-cors", typeof(SetCorsRequest), [CorsAllowedOriginsPath]);
}
