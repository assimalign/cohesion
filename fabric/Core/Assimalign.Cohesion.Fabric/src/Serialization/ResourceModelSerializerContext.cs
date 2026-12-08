using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Assimalign.Cohesion.Fabric.Serialization;

/// <summary>
/// Lists the resource types a model serializer can read, one per category.
/// </summary>
public sealed class ResourceModelSerializerContext
{
    private readonly Dictionary<ResourceCategory, ResourceReader> _readers = [];

    /// <summary>
    /// Adds a resource type.
    /// </summary>
    /// <typeparam name="TResource">The resource type.</typeparam>
    /// <returns>The context.</returns>
    /// <exception cref="InvalidOperationException">A type for the same category was already added.</exception>
    public ResourceModelSerializerContext Add<TResource>() where TResource : Resource, IResourceReadable<TResource>
    {
        var category = TResource.Category;
        if (!_readers.TryAdd(category, static (address, reader) => TResource.Read(address, reader)))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.SerializerCategoryDuplicate, category));
        }
        return this;
    }

    internal bool TryGetReader(ResourceCategory category, [NotNullWhen(true)] out ResourceReader? reader)
        => _readers.TryGetValue(category, out reader);

    internal delegate Resource ResourceReader(ResourceAddress address, ResourceModelReader reader);
}
