using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.IdentityHub;

/// <summary>
/// Configures an app registered with <see cref="IIdentityHubApplicationBuilder.AddApp"/>.
/// </summary>
/// <remarks>
/// A non-empty <see cref="ClientSecret"/> enables the client-credentials grant.
/// <see cref="AllowDeviceAuthorization"/> independently enables the OAuth device grant.
/// Every value in <see cref="Audiences"/> must also be declared through
/// <see cref="IIdentityHubApplicationBuilder.AddAudience(string)"/>.
/// </remarks>
public sealed class IdentityHubAppOptions
{
    /// <summary>
    /// Gets or sets the secret a confidential client presents as <c>client_secret</c>.
    /// Leave it <see langword="null"/> to disable the client credentials grant.
    /// </summary>
    public string? ClientSecret { get; set; }

    /// <summary>
    /// Gets or sets whether this app may initiate device authorization.
    /// </summary>
    public bool AllowDeviceAuthorization { get; set; }

    /// <summary>
    /// Gets or sets the lifetime of tokens issued to this app.
    /// </summary>
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets the audience identifiers this app may request.
    /// </summary>
    public IList<string> Audiences { get; } = new List<string>();
}
