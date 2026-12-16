using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.IdentityHub;

/// <summary>
/// Describes the contents of an app registration before it is materialized into an immutable
/// <see cref="IdentityApp"/>. It is how a registration is written in code, and how a stored
/// one is changed.
/// </summary>
/// <remarks>
/// <para>
/// A descriptor validates nothing by itself: <see cref="IdentityApp.Create(IdentityAppDescriptor)"/>
/// checks the whole registration at once and snapshots it, so changing the descriptor
/// afterwards changes no registration. The parts that carry a grammar of their own, such as a
/// redirect or a credential, are validated when they are created.
/// </para>
/// <para>
/// To change a stored registration, start from <see cref="From"/>, edit, create the
/// replacement, and store it with <see cref="IIdentityAppRegistry.TryReplaceAsync"/> under
/// the version that was read.
/// </para>
/// </remarks>
public sealed class IdentityAppDescriptor
{
    /// <summary>
    /// Gets or sets the registration's identifier: the OAuth <c>client_id</c>. Required at
    /// materialization. A registration defined in code derives it from a name with
    /// <see cref="IdentityAppId.FromName"/>.
    /// </summary>
    public IdentityAppId Id { get; set; }

    /// <summary>
    /// Gets or sets the name a person is shown for the application: 1 to 128 characters with no
    /// control character. When it is <see langword="null"/>, the identifier's text is shown.
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Gets or sets what the application is, in words a person is shown: at most 256 characters.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Gets or sets the grants the application may use to obtain tokens. The default is
    /// <see cref="IdentityAppGrants.None"/>: a registration that only exposes an API.
    /// </summary>
    public IdentityAppGrants Grants { get; set; }

    /// <summary>
    /// Gets or sets how long an access token issued to the application is valid: greater than
    /// zero and at most <see cref="IdentityApp.MaxAccessTokenLifetime"/>. The default is
    /// <see cref="IdentityApp.DefaultAccessTokenLifetime"/>.
    /// </summary>
    public TimeSpan AccessTokenLifetime { get; set; } = IdentityApp.DefaultAccessTokenLifetime;

    /// <summary>
    /// Gets the URIs a user may be sent back to after the authorization code grant.
    /// </summary>
    public IList<IdentityAppRedirect> Redirects { get; } = new List<IdentityAppRedirect>();

    /// <summary>
    /// Gets what the application proves its identity with.
    /// </summary>
    public IList<IdentityAppCredential> Credentials { get; } = new List<IdentityAppCredential>();

    /// <summary>
    /// Gets the audiences of the API the registration exposes.
    /// </summary>
    public IList<IdentityAppAudience> Audiences { get; } = new List<IdentityAppAudience>();

    /// <summary>
    /// Gets the scopes of the API the registration exposes.
    /// </summary>
    public IList<IdentityAppScope> Scopes { get; } = new List<IdentityAppScope>();

    /// <summary>
    /// Gets the roles of the API the registration exposes.
    /// </summary>
    public IList<IdentityAppRole> Roles { get; } = new List<IdentityAppRole>();

    /// <summary>
    /// Gets the permissions the application holds on APIs.
    /// </summary>
    public IList<IdentityAppPermission> Permissions { get; } = new List<IdentityAppPermission>();

    /// <summary>
    /// Creates a descriptor that holds the contents of a registration, as the starting point of
    /// a replacement.
    /// </summary>
    /// <remarks>
    /// <see cref="IdentityApp.IsLocked"/> and <see cref="IdentityApp.Version"/> are not
    /// contents: a registry sets them, so they are not copied.
    /// </remarks>
    /// <param name="app">The registration to copy.</param>
    /// <returns>A descriptor the caller may change freely.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="app"/> is <see langword="null"/>.</exception>
    public static IdentityAppDescriptor From(IdentityApp app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var descriptor = new IdentityAppDescriptor
        {
            Id = app.Id,
            DisplayName = app.DisplayName,
            Description = app.Description,
            Grants = app.Grants,
            AccessTokenLifetime = app.AccessTokenLifetime,
        };

        Copy(app.Redirects, descriptor.Redirects);
        Copy(app.Credentials, descriptor.Credentials);
        Copy(app.Audiences, descriptor.Audiences);
        Copy(app.Scopes, descriptor.Scopes);
        Copy(app.Roles, descriptor.Roles);
        Copy(app.Permissions, descriptor.Permissions);
        return descriptor;
    }

    private static void Copy<T>(IReadOnlyList<T> source, IList<T> destination)
    {
        for (int index = 0; index < source.Count; index++)
        {
            destination.Add(source[index]);
        }
    }
}
