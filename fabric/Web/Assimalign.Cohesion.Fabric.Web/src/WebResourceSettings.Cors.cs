using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// Declares the origins permitted to make cross-origin requests.
/// </summary>
public sealed class WebResourceCorsSettings
{
    /// <summary>
    /// Gets the permitted origins.
    /// </summary>
    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];
}
