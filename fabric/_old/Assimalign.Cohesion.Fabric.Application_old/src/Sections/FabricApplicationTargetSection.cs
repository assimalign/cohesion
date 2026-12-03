using System;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides a scope for resources that apply only on one platform.
/// </summary>
public abstract class FabricApplicationTargetSection : IFabricApplicationResourceCollection
{
    private readonly IFabricApplicationBuilder _app;
    private readonly FabricApplicationTarget _platform;
    private readonly bool _runsPrivileged;

    /// <summary>
    /// Creates the section for a platform targeted by the application.
    /// </summary>
    /// <param name="app">The application builder.</param>
    /// <param name="platform">The platform associated with the declaration.</param>
    /// <param name="runsPrivileged">Whether the platform can satisfy elevated requirements.</param>
    /// <exception cref="InvalidOperationException">The application does not target the platform.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    protected FabricApplicationTargetSection(IFabricApplicationBuilder app, FabricApplicationTarget platform, bool runsPrivileged)
    {
        if (!app.TargetPlatforms.Contains(platform))
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.UntargetedPlatformSection, app.Name, platform, platform.Word));
        }
        this._app = app;
        this._platform = platform;
        this._runsPrivileged = runsPrivileged;
    }

    /// <summary>
    /// Registers a declaration that applies on this section’s platform.
    /// </summary>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="name">The name to use.</param>
    /// <param name="declaration">The declaration to apply.</param>
    /// <param name="defaults">The defaults provided by the resource type, when available.</param>
    /// <returns>The identity of the registered resource.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration conflicts with the application, platform or another declaration.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    protected ResourceIdentity Declare(
        ResourceTypeName type, string name, ResourceDeclaration declaration, IFabricResourceDeclarationInitializer? defaults = null)
        => _app.Declare(type, name, declaration, defaults, _platform, _runsPrivileged);

    ResourceSection<TResource, TDeclaration> IFabricApplicationResourceCollection.CreateResourceSection<TResource, TDeclaration>(
        ResourceTypeName type, IFabricResourceDeclarationInitializer? defaults, Func<ResourceIdentity, TResource> create)
        => new(this, type, defaults, create);

    ResourceIdentity IFabricApplicationResourceCollection.Declare(
        ResourceTypeName type, string name, ResourceDeclaration declaration, IFabricResourceDeclarationInitializer? defaults)
        => Declare(type, name, declaration, defaults);
}
