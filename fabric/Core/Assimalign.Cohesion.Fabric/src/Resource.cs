using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides identity and binding registration for a typed resource.
/// </summary>
public abstract class Resource : IBindableResource
{
    private readonly List<IResourceBinding> _bindings = [];
    private Dictionary<string, string> _metadata = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a resource.
    /// </summary>
    protected Resource()
    {
        Bindings = _bindings.AsReadOnly();
    }

    /// <inheritdoc />
    public virtual ResourceId Id => new(Name, Category);

    /// <inheritdoc />
    public abstract ResourceName Name { get; }

    /// <inheritdoc />
    public abstract ResourceCategory Category { get; }

    /// <inheritdoc />
    public IDictionary<string, string> Metadata => _metadata;

    /// <inheritdoc />
    public IReadOnlyList<IResourceBinding> Bindings { get; }

    IResourceProperties? IResource.Properties => null;

    /// <summary>
    /// Gets or sets whether a remote change may replace this resource's properties. The default is
    /// <see langword="true"/>. What can change is limited to what the resource's definition lists.
    /// </summary>
    public bool AllowStateChange { get; set; } = true;

    /// <summary>
    /// Copies the resource for a desired-state transformation, keeping its identity and bindings.
    /// </summary>
    /// <returns>A copy with its own metadata dictionary.</returns>
    protected Resource Detach() => DetachCore();

    internal virtual Resource DetachCore()
    {
        var copy = (Resource)MemberwiseClone();
        copy._metadata = new Dictionary<string, string>(_metadata, StringComparer.Ordinal);
        return copy;
    }

    /// <inheritdoc />
    public void Bind(IResourceBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        OnBind(binding);
        _bindings.Add(binding);
    }

    internal void BindDeserialized(IResourceBinding binding) => _bindings.Add(binding);

    /// <summary>
    /// Runs before a binding is added to this resource.
    /// </summary>
    /// <param name="binding">The binding being added.</param>
    protected virtual void OnBind(IResourceBinding binding) { }

    /// <summary>
    /// Writes the resource's properties.
    /// </summary>
    /// <param name="writer">The writer, positioned inside the resource's properties object.</param>
    /// <remarks>
    /// A model serializer calls this for each resource it writes; the method writes property names and values only.
    /// A type that a model serializer reads back also implements <see cref="IResourceReadable{TSelf}"/>, whose
    /// <c>Read</c> accepts what this writes. The base method throws: a type that is never serialized does not
    /// override it.
    /// </remarks>
    /// <exception cref="NotSupportedException">The resource type does not write its properties.</exception>
    protected internal virtual void WriteProperties(ResourceModelWriter writer)
        => throw new NotSupportedException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ResourceNotWritable, GetType().FullName));

    /// <summary>
    /// Creates the definition that registers this resource in a built model.
    /// </summary>
    /// <param name="dependsOn">The IDs of resources in the same model that must be applied first.</param>
    /// <returns>A definition that wraps this resource.</returns>
    /// <remarks>
    /// The model build calls this once per build, after the resource's prerequisites are final. A package
    /// overrides it to return its own definition type. The returned definition must wrap this resource.
    /// </remarks>
    protected internal virtual ResourceDefinition CreateDefinition(IReadOnlyList<ResourceId> dependsOn) => new(this, dependsOn);
}
