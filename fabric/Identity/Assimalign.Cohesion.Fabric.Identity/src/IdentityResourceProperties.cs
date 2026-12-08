using System;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The desired properties of an application identity.
/// </summary>
public class IdentityResourceProperties : ResourceProperties
{
    private readonly IdentityResource _resource;
    private IdentityId? _identityId;

    internal IdentityResourceProperties(IdentityResource resource)
    {
        _resource = resource;
    }

    /// <summary>
    /// Gets the principal ID used in role assignments.
    /// </summary>
    /// <remarks>
    /// The ID is derived from the owning tenant, application, and identity resource ID when a model that declares
    /// the identity through <c>AddIdentity</c>, <c>WithIdentity</c> or a role assignment is built.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The identity has no principal ID yet: no model that declares it through <c>AddIdentity</c>, <c>WithIdentity</c>
    /// or a role assignment has been built. A build that adds it only as a plain resource assigns none.
    /// </exception>
    public IdentityId IdentityId
    {
        get => _identityId ?? throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
            IdentityErrorMessages.IdentityPrincipalUnassigned, _resource.Id));
        internal set => _identityId = value;
    }

    /// <summary>
    /// Gets or sets a description of the identity.
    /// </summary>
    public string? Description { get; set; }
}
