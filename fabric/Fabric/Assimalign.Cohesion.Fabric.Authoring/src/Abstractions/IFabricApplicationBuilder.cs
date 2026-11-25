using System;
using System.Collections.Generic;
using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares a fabric application and builds it for execution.
/// </summary>
public interface IFabricApplicationBuilder : IResourceScope
{
    /// <summary>Gets the application name.</summary>
    string Name { get; }

    /// <summary>Gets the fixed list of target platforms.</summary>
    IReadOnlyList<Platform> TargetPlatforms { get; }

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

    /// <summary>Refuses a write after the application has been built.</summary>
    /// <param name="what">The subject of the write.</param>
    /// <exception cref="InvalidOperationException">The application has already been built.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void RefuseAfterBuild(string what);

    /// <summary>Tracks a declaration that references a resource until an Add verb receives it.</summary>
    /// <param name="declaration">The declaration to track.</param>
    /// <param name="resource">The referenced resource name.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Wait(ResourceDeclaration declaration, string resource);

    /// <summary>Removes the declaration from the builder's pending declarations.</summary>
    /// <param name="declaration">The declaration that arrived at an Add verb.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Arrived(ResourceDeclaration declaration);

    /// <summary>Reserves a name or reference that only one resource may use.</summary>
    /// <param name="key">The item being reserved.</param>
    /// <param name="holder">The name of the resource reserving it.</param>
    /// <returns>The resource that already holds the claim, or null on success.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    string? Claim(string key, string holder);

    /// <summary>Registers a declaration for a single platform.</summary>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="name">The name to use.</param>
    /// <param name="declaration">The declaration to apply.</param>
    /// <param name="defaults">The defaults provided by the resource type, when available.</param>
    /// <param name="onlyOn">The platform of the declaration.</param>
    /// <param name="runsPrivileged">Whether the platform can satisfy elevated requirements.</param>
    /// <returns>The identity of the registered resource.</returns>
    /// <exception cref="ArgumentException">A name or declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration conflicts with the application, platform or another declaration.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    ResourceIdentity Declare(ResourceTypeName type, string name, ResourceDeclaration declaration,
        IResourceDeclarationDefaults? defaults, Platform onlyOn, bool runsPrivileged);
}
