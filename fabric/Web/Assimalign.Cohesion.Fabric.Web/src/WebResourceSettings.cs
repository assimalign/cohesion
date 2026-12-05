using System;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// Declares the desired settings for a Web resource.
/// </summary>
public sealed class WebResourceSettings
{
    /// <summary>
    /// Gets or sets the cross-origin request settings.
    /// </summary>
    public WebResourceCorsSettings Cors { get; set; } = new();

    /// <summary>
    /// Gets or sets the upstream service URL.
    /// </summary>
    public ResourceValue<Uri>? UpstreamUrl { get; set; }
}
