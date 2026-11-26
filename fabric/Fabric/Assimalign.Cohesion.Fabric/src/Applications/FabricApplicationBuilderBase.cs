using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Fabric.Internal;
using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Records and validates AppHost declarations for an application builder.</summary>
public abstract class FabricApplicationBuilderBase : IFabricApplicationBuilder
{
    private readonly List<DeclarationContext> _resources = new();
    private readonly Dictionary<ResourceDeclaration, string> _waiting = new();
    private readonly Dictionary<string, string> _claims = new();
    private int _isBuilt;

    /// <summary>Initializes a builder with its application name and target platforms.</summary>
    /// <param name="name">The name of the application.</param>
    /// <param name="targetPlatforms">The platforms targeted by the application.</param>
    protected FabricApplicationBuilderBase(string name, FabricApplicationTarget[] targetPlatforms)
    {
        Name = name;
        TargetPlatforms = Array.AsReadOnly(targetPlatforms);
        Environment = new EnvironmentSection(this);
        Authorization = new AuthorizationSection(this);
    }

    /// <summary>
    /// Gets the application name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the fixed list of target platforms.
    /// </summary>
    public IReadOnlyList<FabricApplicationTarget> TargetPlatforms { get; }

    /// <summary>
    /// Gets the section that declares environment and application dependencies.
    /// </summary>
    public EnvironmentSection Environment { get; }

    /// <summary>
    /// Gets the section for application-level roles and assignments.
    /// </summary>
    public AuthorizationSection Authorization { get; }

    void IFabricApplicationBuilder.Add(string name, object declaration)
    {
    }

    /// <summary>Builds the application and closes it to further declarations.</summary>
    /// <returns>The built application.</returns>
    /// <exception cref="InvalidOperationException">The builder has already built, a declaration was left unused, or a role grants nothing.</exception>
    public abstract IFabricApplication Build();

    IFabricApplication IFabricApplicationBuilder.Build() => Build();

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
        Authorization.RefuseRolesOfAbsentAreas([.. _resources.Select(resource => resource.Identity.Type)]);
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

    void IFabricApplicationBuilder.RefuseAfterBuild(string what) => RefuseAfterBuild(what);

    private void RefuseAfterBuild(string what)
    {
        if (Volatile.Read(ref _isBuilt) != 0)
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DeclarationAfterBuild, what));
        }
    }

    void IFabricApplicationBuilder.Wait(ResourceDeclaration declaration, string resource)
    {
        RefuseAfterBuild($"The declaration that refers to '{resource}'");
        _waiting.TryAdd(declaration, resource);
    }

    void IFabricApplicationBuilder.Arrived(ResourceDeclaration declaration) => _waiting.Remove(declaration);

    string? IFabricApplicationBuilder.Claim(string key, string holder) => _claims.TryAdd(key, holder) ? null : _claims[key];

    ResourceIdentity IFabricApplicationResourceCollection.Declare(
        ResourceTypeName type, string name, ResourceDeclaration declaration, IResourceDeclarationInitializer? defaults)
        => Declare(type, name, declaration, defaults, onlyOn: null, runsPrivileged: false);

    ResourceIdentity IFabricApplicationBuilder.Declare(ResourceTypeName type, string name,
        ResourceDeclaration declaration, IResourceDeclarationInitializer? defaults, FabricApplicationTarget onlyOn, bool runsPrivileged)
        => Declare(type, name, declaration, defaults, onlyOn, runsPrivileged);

    private ResourceIdentity Declare(ResourceTypeName type, string name, ResourceDeclaration declaration,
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
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateResourceDeclaration, type, name, Name));
        }
        var identity = new ResourceIdentity(this, null, type, new ResourceName(name), onlyOn);
        var context = new DeclarationContext(this, identity, defaults, runsPrivileged);
        declaration.Declare(context);
        _resources.Add(context);
        return identity;
    }
}
