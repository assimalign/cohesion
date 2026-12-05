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
    /// The ID is derived from the owning tenant, application, and identity resource ID when the model is built.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The identity has yet to be built into a model.</exception>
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
