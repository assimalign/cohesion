using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the base for declared and referenced resources.
/// </summary>
public abstract class Resource : IResource
{
    /// <summary>
    /// Initializes the resource with its identity.
    /// </summary>
    /// <param name="identity">The identity of the resource.</param>
    protected Resource(ResourceIdentity identity)
    {
        Identity = identity;
    }

    /// <summary>
    /// Gets the name of the resource.
    /// </summary>
    public string Name => Identity.Name.Value;

    /// <summary>
    /// Gets the identity used to build references to the resource.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ResourceIdentity Identity { get; }

    /// <summary>
    /// Creates a structural reference to a named output.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <returns>The structural output reference.</returns>
    protected FabricRef OutputRef(string name)
        => new(Identity.Type, Identity.Name, "outputs/" + name) { Application = Identity.Application };

    /// <summary>
    /// Creates a typed handle for a named output.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="name">The name to use.</param>
    /// <returns>The typed output handle.</returns>
    protected Output<T> OutputOf<T>(string name) where T : notnull => new(OutputRef(name), Identity);

    /// <inheritdoc />
    public override string ToString() => FabricDeclarationException.MarkReference($"the resource '{Name}'");
}
