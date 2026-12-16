using System;

namespace Assimalign.Cohesion.IdentityHub;

/// <summary>
/// One permission an app registration holds on an API: the registration that exposes the API,
/// the name of the scope or role, and how the permission is exercised.
/// </summary>
/// <remarks>
/// <para>
/// <b>A permission is the most the hub will issue, not a request awaiting approval.</b> The
/// hub never puts a scope or role into a token for a registration that does not hold the
/// matching permission. Where a user's consent is asked for, it narrows a delegated
/// permission for that user; it never widens one.
/// </para>
/// <para>
/// A permission refers to its API by the registration's identifier (<see cref="Resource"/>)
/// and the name of the scope or role (<see cref="Name"/>), so that code can state it:
/// <see cref="IdentityAppId.FromName"/> gives the identifier of an API defined under a name.
/// The reference is resolved when a token is issued: a permission whose API or name does not
/// exist then grants nothing.
/// <see langword="default"/> is not a permission and every registration boundary refuses it.
/// </para>
/// </remarks>
public readonly record struct IdentityAppPermission
{
    /// <summary>
    /// Initializes a permission.
    /// </summary>
    /// <param name="resource">The identifier of the registration that exposes the API.</param>
    /// <param name="name">The name of the scope or role.</param>
    /// <param name="kind">How the permission is exercised.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="resource"/> or <paramref name="name"/> is <see langword="default"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not a permission kind.</exception>
    public IdentityAppPermission(
        IdentityAppId resource,
        IdentityAppPermissionName name,
        IdentityAppPermissionKind kind)
    {
        if (resource.Value == Guid.Empty)
        {
            throw new ArgumentException(ErrorMessages.AppIdRequired, nameof(resource));
        }

        if (name.Value is null)
        {
            throw new ArgumentException(ErrorMessages.PermissionNameRequired, nameof(name));
        }

        if (kind is not (IdentityAppPermissionKind.Delegated or IdentityAppPermissionKind.Application))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, ErrorMessages.PermissionKindInvalid);
        }

        Resource = resource;
        Name = name;
        Kind = kind;
    }

    /// <summary>
    /// Gets the identifier of the registration that exposes the API.
    /// </summary>
    public IdentityAppId Resource { get; }

    /// <summary>
    /// Gets the name of the scope or role.
    /// </summary>
    public IdentityAppPermissionName Name { get; }

    /// <summary>
    /// Gets how the permission is exercised.
    /// </summary>
    public IdentityAppPermissionKind Kind { get; }

    /// <summary>
    /// Creates a permission on a scope of an API, exercised on behalf of a signed-in user.
    /// </summary>
    /// <param name="resource">The identifier of the registration that exposes the API.</param>
    /// <param name="scope">The name of the scope.</param>
    /// <returns>The delegated permission.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="resource"/> or <paramref name="scope"/> is <see langword="default"/>.
    /// </exception>
    public static IdentityAppPermission Delegated(IdentityAppId resource, IdentityAppPermissionName scope)
    {
        return new IdentityAppPermission(resource, scope, IdentityAppPermissionKind.Delegated);
    }

    /// <summary>
    /// Creates a permission on a role of an API, exercised by the application as itself.
    /// </summary>
    /// <param name="resource">The identifier of the registration that exposes the API.</param>
    /// <param name="role">The name of the role, which allows <see cref="IdentityAppRoleMembers.Applications"/>.</param>
    /// <returns>The application permission.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="resource"/> or <paramref name="role"/> is <see langword="default"/>.
    /// </exception>
    public static IdentityAppPermission Application(IdentityAppId resource, IdentityAppPermissionName role)
    {
        return new IdentityAppPermission(resource, role, IdentityAppPermissionKind.Application);
    }

    /// <summary>
    /// Returns the permission as the API's identifier, the name, and how it is exercised, such
    /// as <c>bec0a3ee-3f3c-599e-bd0b-3b7194e035ba/orders.read (Delegated)</c>.
    /// </summary>
    /// <returns>The permission as text, or an empty string for <see langword="default"/>.</returns>
    public override string ToString()
    {
        return Resource.Value == Guid.Empty ? string.Empty : $"{Resource}/{Name} ({Kind})";
    }
}
