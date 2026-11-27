using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Fabric.Internal;
using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Records and validates an application's resource declarations.</summary>
public abstract class FabricApplicationResourceCollection : IFabricApplicationResourceCollection
{
    private readonly List<DeclarationContext> _resources = new();
    private readonly Dictionary<ResourceDeclaration, string> _waiting = new();
    private readonly Dictionary<string, string> _claims = new();
    private int _isBuilt;

    /// <summary>Gets the owning application's name for declaration diagnostics.</summary>
    protected internal abstract string ApplicationName { get; }

    /// <summary>Gets the owning application's targets for declaration validation.</summary>
    protected internal abstract IReadOnlyList<FabricApplicationTarget> ApplicationTargets { get; }

    /// <summary>Gets the section used to validate role assignments.</summary>
    protected internal abstract AuthorizationSection ApplicationAuthorization { get; }

    /// <summary>Creates the environment section for this application's declarations.</summary>
    /// <returns>The environment section.</returns>
    protected EnvironmentSection CreateEnvironmentSection() => new(this);

    /// <summary>Creates the authorization section for this application's declarations.</summary>
    /// <returns>The authorization section.</returns>
    protected AuthorizationSection CreateAuthorizationSection() => new(this);

    /// <summary>Closes the builder to further declarations.</summary>
    /// <exception cref="InvalidOperationException">The builder has already built an application.</exception>
    protected void CloseDeclarations()
    {
        if (Interlocked.Exchange(ref _isBuilt, 1) != 0)
        {
            throw new InvalidOperationException(ErrorMessages.ApplicationAlreadyBuilt);
        }
    }

    /// <summary>Checks for unused declarations and assignments that reach no declared area.</summary>
    /// <exception cref="InvalidOperationException">A declaration was left unused or an assignment grants nothing.</exception>
    protected void ValidateDeclarations()
    {
        if (_waiting.Count > 0)
        {
            var (declaration, resource) = _waiting.First();
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.UnusedDeclaration, declaration.GetDeclarationTypeName(), resource));
        }
        ApplicationAuthorization.RefuseRolesOfAbsentAreas([.. _resources.Select(resource => resource.Identity.Type)]);
    }

    /// <summary>Gets the number of recorded resource declarations.</summary>
    protected int ResourceCount => _resources.Count;

    /// <summary>Formats the recorded declaration for the named resource.</summary>
    /// <param name="name">The name of the resource.</param>
    /// <returns>The formatted description.</returns>
    /// <exception cref="InvalidOperationException">The name does not identify exactly one declaration.</exception>
    protected string DescribeResource(string name) => _resources.Single(resource => resource.Identity.Name.Value == name).Describe();

    /// <summary>Gets the identities and formatted descriptions of the recorded resources.</summary>
    /// <returns>The recorded resources in declaration order.</returns>
    protected (ResourceIdentity Identity, string Description)[] DescribeResources()
        => _resources.Select(resource => (resource.Identity, resource.Describe())).ToArray();

    internal void RefuseAfterBuild(string what)
    {
        if (Volatile.Read(ref _isBuilt) != 0)
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DeclarationAfterBuild, what));
        }
    }

    internal void Wait(ResourceDeclaration declaration, string resource)
    {
        RefuseAfterBuild($"The declaration that refers to '{resource}'");
        _waiting.TryAdd(declaration, resource);
    }

    internal void Arrived(ResourceDeclaration declaration) => _waiting.Remove(declaration);

    internal string? Claim(string key, string holder) => _claims.TryAdd(key, holder) ? null : _claims[key];

    ResourceIdentity IFabricApplicationResourceCollection.Declare(
        ResourceTypeName type, string name, ResourceDeclaration declaration, IResourceDeclarationInitializer? defaults)
        => Declare(type, name, declaration, defaults, onlyOn: null, runsPrivileged: false);

    /// <summary>Registers a resource declaration with its platform scope.</summary>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="name">The resource name.</param>
    /// <param name="declaration">The declaration to apply.</param>
    /// <param name="defaults">The resource type's initializer, if available.</param>
    /// <param name="onlyOn">The target for a platform-specific declaration.</param>
    /// <param name="runsPrivileged">Whether the scope can satisfy elevated requirements.</param>
    /// <returns>The identity of the registered resource.</returns>
    protected ResourceIdentity Declare(ResourceTypeName type, string name, ResourceDeclaration declaration,
        IResourceDeclarationInitializer? defaults, FabricApplicationTarget? onlyOn, bool runsPrivileged)
    {
        RefuseAfterBuild($"The declaration of '{name}'");
        FabricDeclarationException.ThrowIfInvalidName(name, "a resource name");
        if (declaration is null)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NullDeclaration, name));
        }
        declaration.Arrived();
        if (_resources.Exists(other => other.Identity.Type == type && other.Identity.Name.Value == name))
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateResourceDeclaration, type, name, ApplicationName));
        }
        var identity = new ResourceIdentity(this, null, type, new ResourceName(name), onlyOn);
        var context = new DeclarationContext(this, identity, defaults, runsPrivileged);
        declaration.Declare(context);
        _resources.Add(context);
        return identity;
    }
}
