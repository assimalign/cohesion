using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.Web;

public sealed class WebResourceProperties : ProgramResourceProperties
{

    public WebCorsProperties Cors { get; set; } = new();
}
