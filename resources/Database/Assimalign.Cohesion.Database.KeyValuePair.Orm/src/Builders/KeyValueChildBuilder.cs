using System;
using System.Diagnostics;
using System.Globalization;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm;

/// <summary>
/// Names the segment between the parent key and the child key.
/// </summary>
[DebuggerDisplay("KeyValueChildBuilder")]
[DebuggerTypeProxy(typeof(KeyValueChildBuilder.DebugView))]
public sealed class KeyValueChildBuilder
{
    private readonly IOrmEntityNavigation _navigation;
    private readonly Action<string, Type?> _setName;

    internal KeyValueChildBuilder(IOrmEntityNavigation navigation, Action<string, Type?> setName)
    {
        _navigation = navigation;
        _setName = setName;
    }

    /// <summary>
    /// Names the segment between the parent key and the child key.
    /// </summary>
    /// <remarks>
    /// For a one-to-one relationship between two classes, use <see cref="HasSegment{TChild}"/> to name the child.
    /// </remarks>
    /// <param name="segment">The segment name.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="segment"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The relationship is one-to-one between two classes or the model is already built.</exception>
    public KeyValueChildBuilder HasSegment(string segment)
        => SetSegment(segment, null);

    /// <summary>
    /// Names the segment between the parent key and the child key and the class that holds the reference.
    /// </summary>
    /// <remarks>
    /// A one-to-one relationship between two classes requires this overload to identify the child.
    /// See <see cref="OrmRelationshipBuilder{TEntity, TRelated, TRelationship}.WithOne"/> for how the build chooses the dependent class.
    /// </remarks>
    /// <typeparam name="TChild">The class that holds the reference.</typeparam>
    /// <param name="segment">The segment name.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="segment"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The class cannot hold this reference or the model is already built.</exception>
    public KeyValueChildBuilder HasSegment<TChild>(string segment) where TChild : class
        => SetSegment(segment, typeof(TChild));

    private KeyValueChildBuilder SetSegment(string segment, Type? dependent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segment);
        if (dependent is null && _navigation.Source != _navigation.Target && !_navigation.IsCollection && !_navigation.Inverse.IsCollection)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DependentMissing,
                _navigation.Source.Type.Name, _navigation.Target.Type.Name, segment));
        }

        _setName(segment, dependent);
        return this;
    }

    private sealed class DebugView
    {
        public DebugView(KeyValueChildBuilder builder)
        {
            _ = builder;
        }
    }
}
