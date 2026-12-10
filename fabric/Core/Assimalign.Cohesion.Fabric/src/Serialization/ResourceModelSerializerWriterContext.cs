using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;

namespace Assimalign.Cohesion.Fabric.Serialization;

public sealed class ResourceModelSerializerWriterContext
{
    private readonly Dictionary<ResourceCategory, ResourceModelConverter> _converters = [];
    private readonly ResourceModelWriter __writer;


    /// <summary>
    /// Captures the registered converters and format factories.
    /// </summary>
    internal ResourceModelSerializerWriterContext(ResourceModelWriter writer, IReadOnlyList<ResourceModelConverter> converters)
    {
        _converters = converters.ToDictionary(k => k.Category, v => v);
        __writer = writer;
    }

    /// <summary>
    /// 
    /// </summary>
    public ResourceModelWriter Writer => __writer;

    /// <summary>
    /// Gets the resource model converters.
    /// </summary>
    public IReadOnlyCollection<ResourceModelConverter> Converter => _converters.Values;

    /// <summary>
    /// Checks whether a reader is registered for a category.
    /// </summary>
    /// <param name="category">The category to look up.</param>
    /// <returns><see langword="true"/> if a reader is registered for the category.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="category"/> is <see langword="null"/>.</exception>
    public bool Contains(ResourceCategory category)
    {
        return _converters.ContainsKey(category);
    }

    /// <summary>
    /// Finds a registered converter of the requested type.
    /// </summary>
    /// <typeparam name="TConverter"></typeparam>
    /// <param name="category"></param>
    /// <param name="converter"></param>
    /// <returns></returns>
    public bool TryGetConverter<TConverter>(ResourceCategory category, [NotNullWhen(true)] out TConverter? converter) where TConverter : ResourceModelConverter
    {
        converter = null;

        if (_converters.TryGetValue(category, out var item) && item is TConverter converter1)
        {
            converter = converter1;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Finds a registered converter for a resource category.
    /// </summary>
    /// <param name="category"></param>
    /// <param name="converter"></param>
    /// <returns></returns>
    internal bool TryGetConverter(ResourceCategory category, [NotNullWhen(true)] out ResourceModelConverter? converter)
    {
        return _converters.TryGetValue(category, out converter);
    }
}
