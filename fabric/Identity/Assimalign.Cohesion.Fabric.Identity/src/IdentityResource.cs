namespace Assimalign.Cohesion.Fabric;

/// <summary>Represents a named Identity resource in an application.</summary>
public abstract class IdentityResource : IResource
{
    protected IdentityResource(ResourceName name, ResourceCategory category)
    {
        Name = name;
        Category = category;
        Id = GetResourceId(category, name);
    }

    /// <inheritdoc />
    public ResourceId Id { get; }

    /// <inheritdoc />
    public ResourceName Name { get; }

    /// <inheritdoc />
    public ResourceCategory Category { get; }

    /// <summary>Gets the bindings attached to this resource.</summary>
    public ResourceBindingCollection Bindings { get; } = new();

    IResourceBindingCollection IResource.Bindings => Bindings;

    /// <summary>Creates the resource ID used by declarations and references.</summary>
    /// <param name="category">The resource category.</param>
    /// <param name="name">The resource name.</param>
    /// <returns>The resource ID.</returns>
    protected static ResourceId GetResourceId(ResourceCategory category, ResourceName name)
        => (ResourceId)$"{category.Value}/{name.Value}";
}
