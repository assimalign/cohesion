using System;
using System.Diagnostics;
using System.Globalization;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Documents.Orm;

/// <summary>
/// Names the field holding the related key or array of keys.
/// </summary>
[DebuggerDisplay("DocumentReferenceBuilder")]
[DebuggerTypeProxy(typeof(DocumentReferenceBuilder.DebugView))]
public sealed class DocumentReferenceBuilder
{
    private readonly IOrmEntityNavigation _navigation;
    private readonly Action<string, Type?> _setName;

    internal DocumentReferenceBuilder(IOrmEntityNavigation navigation, Action<string, Type?> setName)
    {
        _navigation = navigation;
        _setName = setName;
    }

    /// <summary>
    /// Names the field holding the related key or array of keys.
    /// </summary>
    /// <remarks>
    /// By default the reference is the stored property named after the relationship or the related entity,
    /// or else a field of its own named after the relationship. The name of a direct stored property
    /// selects that property's field, even when it has been renamed. Property names are matched exactly.
    /// The array of keys of a many-to-many relationship is never found by its name.
    /// A one-to-one relationship between two classes requires <see cref="HasField{TDependent}"/>.
    /// </remarks>
    /// <param name="field">The field or stored property name.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The relationship is one-to-one between different classes, or the model is already built.</exception>
    public DocumentReferenceBuilder HasField(string field)
        => SetField(field, null);

    /// <summary>
    /// Names the field holding the related key and the class that holds the reference.
    /// </summary>
    /// <remarks>
    /// By default the reference is the stored property named after the relationship or the related entity,
    /// or else a field of its own named after the relationship. The name of a direct stored property
    /// selects that property's field, even when it has been renamed. Property names are matched exactly.
    /// See <see cref="OrmRelationshipBuilder{TEntity, TRelated, TRelationship}.WithOne"/> for how the build chooses the dependent class.
    /// </remarks>
    /// <typeparam name="TDependent">The class that holds the reference.</typeparam>
    /// <param name="field">The field or stored property name.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The class cannot hold this reference, the relationship is many-to-many, or the model is already built.</exception>
    public DocumentReferenceBuilder HasField<TDependent>(string field) where TDependent : class
        => SetField(field, typeof(TDependent));

    private DocumentReferenceBuilder SetField(string field, Type? dependent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (dependent is null && !_navigation.IsCollection && !_navigation.Inverse.IsCollection && _navigation.Source != _navigation.Target)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DependentMissing,
                _navigation.Source.Type.Name, _navigation.Target.Type.Name, field));
        }

        _setName(field, dependent);
        return this;
    }

    private sealed class DebugView
    {
        public DebugView(DocumentReferenceBuilder builder)
        {
            _ = builder;
        }
    }
}
