using System;
using System.Collections.Generic;
using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Declares a fabric application and builds it for execution.
/// </summary>
public interface IFabricApplicationBuilder : IFabricApplicationResourceCollection
{
    /// <summary>Gets the application name.</summary>
    string Name { get; }

    /// <summary>Gets the fixed list of target platforms.</summary>
    IReadOnlyList<FabricApplicationTarget> TargetPlatforms { get; }

    /// <summary>Gets the section that declares environment and application dependencies.</summary>
    EnvironmentSection Environment { get; }

    /// <summary>Gets the section for application-level roles and assignments.</summary>
    AuthorizationSection Authorization { get; }

    /// <summary>Builds the application and closes it to further declarations.</summary>
    /// <returns>The built application.</returns>
    /// <exception cref="InvalidOperationException">The builder has already built, a declaration was left unused, or a role grants nothing.</exception>
    IFabricApplication Build();

    /// <summary>Reports a compiler error for a declaration made without a section.</summary>
    /// <param name="name">The name to use.</param>
    /// <param name="declaration">The declaration to apply.</param>
    [Obsolete("A resource is declared through its section: app.Web.Add<Projects.X>(name, new() { ... }), "
        + "app.Database.Add<Projects.X>(name, new() { ... }), app.Networking.AddExposure(name, new() { ... }).",
        true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Add(string name, object declaration);

    /// <summary>Registers a declaration for a single platform.</summary>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="name">The name to use.</param>
    /// <param name="declaration">The declaration to apply.</param>
    /// <param name="defaults">The defaults provided by the resource type, when available.</param>
    /// <param name="onlyOn">The platform of the declaration.</param>
    /// <param name="runsPrivileged">Whether the platform can satisfy elevated requirements.</param>
    /// <returns>The identity of the registered resource.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration conflicts with the application, platform or another declaration.</exception>
    protected internal ResourceIdentity Declare(ResourceTypeName type, string name, ResourceDeclaration declaration,
        IResourceDeclarationInitializer? defaults, FabricApplicationTarget onlyOn, bool runsPrivileged);
}
