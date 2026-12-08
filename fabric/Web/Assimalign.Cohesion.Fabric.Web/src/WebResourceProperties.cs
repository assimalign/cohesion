using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.Web;

public sealed class WebResourceProperties : ProgramResourceProperties
{
    /// <summary>
    /// 
    /// </summary>
    public WebCorsProperties Cors { get; set; } = new();

    /// <summary>
    /// Gets or sets the upstream URL, either a literal or an output of another resource resolved at deployment.
    /// </summary>
    public ResourceValue<Uri>? UpstreamUrl { get; set; }
}
