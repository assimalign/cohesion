using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.Web;

public sealed class WebCorsProperties
{


    public IList<string> AllowedOrigins { get; } = new List<string>();
}
