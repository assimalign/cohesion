using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A resource and its apply prerequisites.
/// </summary>
public class ResourceDefinition : IResourceDefinition
{
    /// <summary>
    /// Creates a definition for a resource and the resources it must be applied after.
    /// </summary>
    /// <param name="resource">The resource's desired state.</param>
    /// <param name="dependsOn">The IDs of resources in the same model that must be applied first.</param>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> or <paramref name="dependsOn"/> is <see langword="null"/>.</exception>
    public ResourceDefinition(IResource resource, IReadOnlyList<ResourceId> dependsOn)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(dependsOn);
        Resource = resource;
        DependsOn = Array.AsReadOnly<ResourceId>([.. dependsOn]);
    }

    /// <inheritdoc />
    public IResource Resource { get; }

    /// <inheritdoc />
    public IReadOnlyList<ResourceId> DependsOn { get; }

    /// <summary>
    /// Gets the properties a remote change may replace. A plain definition lists none.
    /// </summary>
    public virtual IReadOnlyList<ResourceWritableProperty> Writable => [];

    /// <summary>
    /// Creates a definition for a copy of the resource with the given properties replaced. The resource of this
    /// definition is left as it is.
    /// </summary>
    /// <param name="changes">The properties to replace. Properties left out keep their current values.</param>
    /// <returns>A definition for the changed copy, with the same prerequisites.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="changes"/> or one of its entries is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="changes"/> is empty, or a value is <see langword="null"/> or has the wrong type.</exception>
    /// <exception cref="InvalidOperationException">
    /// The resource does not allow state change, or a property is not writable or is named twice.
    /// </exception>
    public ResourceDefinition WithChanges(IReadOnlyList<ResourcePropertyChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count == 0)
        {
            throw new ArgumentException(ErrorMessages.ResourceChangeEmpty, nameof(changes));
        }
        if (Resource is not Fabric.Resource resource || !resource.AllowStateChange)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ResourceStateChangeNotAllowed, Resource.Id));
        }

        var writable = Writable;
        var copy = resource.DetachCore();
        var properties = ((IResource)copy).Properties as ResourceProperties;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            ArgumentNullException.ThrowIfNull(change, nameof(changes));
            ResourceWritableProperty? property = null;
            foreach (var candidate in writable)
            {
                if (string.Equals(candidate.Name, change.Property, StringComparison.Ordinal))
                {
                    property = candidate;
                    break;
                }
            }
            if (property is null || properties is null)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ResourcePropertyNotWritable, change.Property, Resource.Id));
            }
            if (!seen.Add(change.Property))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ResourcePropertyChangeRepeated, change.Property, Resource.Id));
            }
            if (change.Value is null || !property.ValueType.IsInstanceOfType(change.Value))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ResourcePropertyChangeValueInvalid, change.Property, property.ValueType.Name), nameof(changes));
            }
            property.Set(properties, change.Value);
        }

        return copy.CreateDefinition(DependsOn);
    }

    /// <summary>
    /// Validates the definition. A plain definition has no rules and completes immediately.
    /// </summary>
    /// <param name="context">The validation context.</param>
    /// <param name="cancellationToken">A token that cancels validation.</param>
    /// <returns>A task that completes when validation finishes.</returns>
    public virtual ValueTask ValidateAsync(
        ResourceValidationContext context, 
        CancellationToken cancellationToken = default)
    {
        return ValueTask.CompletedTask;
    }
}
