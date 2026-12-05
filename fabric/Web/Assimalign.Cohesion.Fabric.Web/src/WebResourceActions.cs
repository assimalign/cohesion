namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// Names the actions a Web resource can expose and the spec paths they write.
/// </summary>
/// <remarks>
/// The action definitions are built by their consumers, so this package carries no action mechanism.
/// </remarks>
public static class WebResourceActions
{
    /// <summary>
    /// The name of the action that replaces the resource's allowed origins.
    /// </summary>
    public const string SetCorsName = "set-cors";

    /// <summary>
    /// The spec path for the list of allowed origins.
    /// </summary>
    public const string CorsAllowedOriginsPath = "spec.cors.allowedOrigins";
}
