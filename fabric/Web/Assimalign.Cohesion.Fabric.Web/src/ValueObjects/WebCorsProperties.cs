using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// The cross-origin settings of a Web resource.
/// </summary>
public sealed class WebCorsProperties
{
    /// <summary>
    /// Gets the origins allowed to call the Web application. Each one is an absolute HTTP or HTTPS origin with a
    /// host and an optional port, which the Web resource's definition checks when the model is validated.
    /// </summary>
    public IList<string> AllowedOrigins { get; } = new List<string>();
}
