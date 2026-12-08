using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// The desired properties of a Web resource.
/// </summary>
public sealed class WebResourceProperties : ProgramResourceProperties
{
    /// <summary>
    /// Gets or sets the cross-origin settings. A change through the resource manager's API may replace them.
    /// </summary>
    public WebCorsProperties Cors { get; set; } = new();

    /// <summary>
    /// Gets or sets the upstream URL, either a literal or an output of another resource resolved at deployment.
    /// </summary>
    public ResourceValue<Uri>? UpstreamUrl { get; set; }
}
