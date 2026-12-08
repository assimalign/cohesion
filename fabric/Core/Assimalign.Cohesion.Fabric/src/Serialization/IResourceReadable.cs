namespace Assimalign.Cohesion.Fabric.Serialization;

/// <summary>
/// Reads a resource of one category from the properties its <see cref="Resource.WriteProperties"/> wrote.
/// </summary>
/// <typeparam name="TSelf">The resource type.</typeparam>
public interface IResourceReadable<TSelf> where TSelf : Resource, IResourceReadable<TSelf>
{
    /// <summary>
    /// Gets the category of every resource of this type.
    /// </summary>
    static abstract ResourceCategory Category { get; }

    /// <summary>
    /// Creates a resource from its address and its properties.
    /// </summary>
    /// <param name="address">The resource's address in the model being read.</param>
    /// <param name="reader">A reader on the resource's properties object.</param>
    /// <returns>The resource, without bindings.</returns>
    /// <remarks>
    /// A property the method does not read makes the model serializer refuse the document, so the method reads every
    /// property it accepts.
    /// </remarks>
    static abstract TSelf Read(ResourceAddress address, ResourceModelReader reader);
}
