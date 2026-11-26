using System;
using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Defines the scope where a provider registers a resource declaration.
/// </summary>
public interface IFabricApplicationResourceCollection
{
    /// <summary>
    /// Registers a declaration in this scope.
    /// </summary>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="name">The name to use.</param>
    /// <param name="declaration">The declaration to apply.</param>
    /// <param name="defaults">The defaults provided by the resource type, when available.</param>
    /// <returns>The identity of the registered resource.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration conflicts with the application, platform or another declaration.</exception>
    /// <remarks>For use by provider packages when implementing a declaring verb.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    ResourceIdentity Declare(
        ResourceTypeName type, string name, ResourceDeclaration declaration, IResourceDeclarationInitializer? defaults = null);
}
