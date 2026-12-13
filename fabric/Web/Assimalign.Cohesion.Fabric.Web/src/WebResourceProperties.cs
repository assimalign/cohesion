using System;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// The desired properties of a Web resource.
/// </summary>
public sealed class WebResourceProperties : ProgramResourceProperties
{
    /// <inheritdoc />
    public WebCorsProperties Cors { get; set; } = new();

    /// <inheritdoc />
    public ResourceValue<Uri>? UpstreamUrl { get; set; }
}
