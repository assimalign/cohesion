using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Orm;

// Deviates from the repo interface-first rule per design decision: databases derive their entity verbs from the shared declarations.
/// <summary>
/// Declares an entity's key, stored values and relationships.
/// </summary>
/// <typeparam name="TEntity">The entity class.</typeparam>
/// <typeparam name="TRelationship">The database's builder for a completed relationship.</typeparam>
[DebuggerDisplay("{Entity.Name,nq}")]
[DebuggerTypeProxy(typeof(OrmEntityBuilder<,>.DebugView))]
public class OrmEntityBuilder<TEntity, TRelationship>
    where TEntity : class, IOrmEntity<TEntity>
{
    private readonly OrmModelBuilder _model;
    private readonly OrmEntityType _entity;
    private readonly Func<IOrmEntityNavigation, Action<string, Type?>, TRelationship> _createRelationship;

    /// <summary>
    /// Declares the entity in a database model.
    /// </summary>
    /// <remarks>
    /// Creating this builder declares the entity, so a database creates one for every entity
    /// even when the application has nothing to configure.
    /// </remarks>
    /// <param name="model">The builder that owns the declaration.</param>
    /// <param name="name">The chosen storage name, or <see langword="null"/> for the database convention.</param>
    /// <param name="createRelationship">
    /// Creates a relationship builder from the declaring navigation and an action that records the name and,
    /// when supplied, the class holding the reference. The build decides which end holds the reference,
    /// so <see cref="IOrmEntityNavigation.IsOnDependent"/> has no meaning before then.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="model"/> or <paramref name="createRelationship"/> is null.</exception>
    /// <exception cref="ArgumentException">The supplied name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The entity is already declared, a base class is declared late, an inherited property is missing or has a different type, or the model is built.</exception>
    public OrmEntityBuilder(OrmModelBuilder model, string? name, Func<IOrmEntityNavigation, Action<string, Type?>, TRelationship> createRelationship)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(createRelationship);
        if (name is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
        }

        _model = model;
        _entity = model.AddEntity<TEntity>(name);
        _createRelationship = createRelationship;
    }

    /// <summary>
    /// Gets the declared entity. Its navigations and key are resolved during the build.
    /// </summary>
    protected IOrmEntityType Entity => _entity;

    /// <summary>
    /// Specifies the key in order, as in <c>line.HasKey(l => l.Order, l => l.Number)</c>.
    /// Each part counts once. A key can refer to relationships declared later in the model.
    /// Without this call the key is the property <c>Id</c>, or else the entity name followed by <c>Id</c>, ignoring case.
    /// </summary>
    /// <param name="key">Selectors for stored values, whole value objects or references held by this entity.</param>
    /// <exception cref="ArgumentNullException">The array or a selector is null.</exception>
    /// <exception cref="ArgumentException">The array is empty or a selector does not select a property.</exception>
    /// <exception cref="InvalidOperationException">The entity inherits its key or the model is already built.</exception>
    public void HasKey(params Expression<Func<TEntity, object?>>[] key)
    {
        _model.EnsureNotBuilt();
        ArgumentNullException.ThrowIfNull(key);
        if (Entity.BaseType is not null)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyInherited,
                typeof(TEntity).Name, _entity.Root.Type.Name));
        }

        if (key.Length == 0)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeySelectorsMissing, typeof(TEntity).Name), nameof(key));
        }

        _entity.KeyPaths = [.. key.Select(part => GetPath(part, nameof(key)))];
    }

    /// <summary>
    /// Selects the value that counts the changes of an entity, as in <c>user.HasVersion(u => u.Version)</c>. A save then fails
    /// with <see cref="OrmErrorCode.Outdated"/> instead of overwriting a change that another save made in the meantime.
    /// </summary>
    /// <remarks>
    /// The save writes the number, and the entity has it afterwards: 1 for a new entity, and one more with every change. The
    /// save compares the number that the entity has with the stored one, so an application can send it to its client and set
    /// the property to what comes back. A changed list of related entities is no change of the entity itself.
    /// </remarks>
    /// <param name="version">
    /// A property with a setter that is stored as <see cref="int"/> or <see cref="long"/> and cannot be null.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="version"/> is null.</exception>
    /// <exception cref="ArgumentException">The selector does not select such a value declared by this entity.</exception>
    /// <exception cref="InvalidOperationException">The entity is stored with its base class, which has the version, or the model is already built.</exception>
    public void HasVersion(Expression<Func<TEntity, object?>> version)
    {
        IOrmTypeMember value = GetValues(version, nameof(version), single: true)[0];
        if (Entity.BaseType is not null)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.VersionInherited,
                typeof(TEntity).Name, _entity.Root.Type.Name));
        }

        // A save sets the property, and a part of a value object cannot be set on its own.
        bool isNumber = ((IOrmScalarType)value.Type).StoredType is { } type && (type == typeof(int) || type == typeof(long));
        _entity.Version = isNumber && value.IsRequired && !value.Name.Contains('.') ? value
            : throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.VersionInvalid, typeof(TEntity).Name, value.Name), nameof(version));
    }

    /// <summary>
    /// Selects one stored value to name it.
    /// </summary>
    /// <param name="member">A direct value or a value inside a value object.</param>
    /// <returns>The builder for the selected value.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="member"/> is null.</exception>
    /// <exception cref="ArgumentException">The selector does not select one stored value declared by this entity.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public OrmMemberBuilder Member(Expression<Func<TEntity, object?>> member)
        => new(_model, GetValues(member, nameof(member), single: true)[0]);

    /// <summary>
    /// Starts a relationship to one entity. Call <c>WithOne</c> or <c>WithMany</c> to complete it.
    /// </summary>
    /// <typeparam name="TRelated">The related entity class.</typeparam>
    /// <param name="navigation">The property leading to the related entity.</param>
    /// <returns>The builder that declares the inverse.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="navigation"/> is null.</exception>
    /// <exception cref="ArgumentException">The selector does not name a writable relationship property of the declared target type.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public OrmRelationshipBuilder<TEntity, TRelated, TRelationship> HasOne<TRelated>(Expression<Func<TEntity, TRelated?>> navigation)
        where TRelated : class, IOrmEntity<TRelated>
        => StartRelationship<TRelated>(navigation, isCollection: false);

    /// <summary>
    /// Starts a relationship to a collection of entities. Call <c>WithOne</c> or <c>WithMany</c> to complete it.
    /// </summary>
    /// <typeparam name="TRelated">The related entity class.</typeparam>
    /// <param name="navigation">The property leading to the related entities.</param>
    /// <returns>The builder that declares the inverse.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="navigation"/> is null.</exception>
    /// <exception cref="ArgumentException">The selector does not name a writable relationship property of the declared target type.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public OrmRelationshipBuilder<TEntity, TRelated, TRelationship> HasMany<TRelated>(Expression<Func<TEntity, IEnumerable<TRelated>?>> navigation)
        where TRelated : class, IOrmEntity<TRelated>
        => StartRelationship<TRelated>(navigation, isCollection: true);

    /// <summary>
    /// Resolves a stored value or all the values under a value object.
    /// </summary>
    /// <param name="selector">The property to resolve.</param>
    /// <param name="parameter">The caller's parameter name for argument errors.</param>
    /// <returns>The selected values in class order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="selector"/> is null.</exception>
    /// <exception cref="ArgumentException">The selector does not lead to a stored property declared by this entity.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    protected IReadOnlyList<IOrmTypeMember> GetValues(Expression<Func<TEntity, object?>> selector,
        [CallerArgumentExpression(nameof(selector))] string? parameter = null)
        => GetValues(selector, parameter, single: false);

    private IReadOnlyList<IOrmTypeMember> GetValues(LambdaExpression selector, string? parameter, bool single)
    {
        _model.EnsureNotBuilt();
        string path = GetPath(selector, parameter);
        if (OrmEntityType.GetValues(Entity, path) is not [var first, ..] values || single && first.Name != path)
        {
            string message = single ? ErrorMessages.MemberNotStored : ErrorMessages.ValuesMissing;
            throw new ArgumentException(_entity.DescribeMissing(path, message), parameter);
        }

        var owner = _entity.GetOwner(type => type.Values.Contains(first));
        return owner == _entity ? values : throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.MemberInherited,
            _entity.Type.Name, path, owner.Type.Name), parameter);
    }

    private OrmRelationshipBuilder<TEntity, TRelated, TRelationship> StartRelationship<TRelated>(LambdaExpression navigation, bool isCollection)
        where TRelated : class, IOrmEntity<TRelated>
    {
        _model.EnsureNotBuilt();
        string name = GetNavigation(_entity, navigation, typeof(TRelated), isCollection);
        return new((inverse, isInverseCollection) =>
        {
            _model.EnsureNotBuilt();
            OrmEntityType target = _model.GetEntity<TRelated>();
            string? inverseName = inverse is null ? null : GetNavigation(target, inverse, typeof(TEntity), isInverseCollection);
            OrmEntityNavigation relationship = new(_entity, name, isCollection, target, inverseName, isInverseCollection);
            _model.AddRelationship(relationship);
            return _createRelationship(relationship, (chosen, dependent) => _model.SetName(relationship, chosen, dependent));
        });
    }

    private static string GetNavigation(OrmEntityType entity, LambdaExpression navigation, Type target, bool isCollection)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        string name = PropertySelector.GetName(navigation)
            ?? throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SelectorInvalid, entity.Type.Name));
        if (!entity.NavigationNames.Contains(name))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NavigationNotWritable, entity.Type.Name, name));
        }

        // A conversion or collection covariance can hide the type declared by the property.
        Expression property = navigation.Body;
        while (property is UnaryExpression conversion)
        {
            property = conversion.Operand;
        }

        Type actual = isCollection && property.Type.IsGenericType ? property.Type.GenericTypeArguments[0] : property.Type;
        return actual == target ? name
            : throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NavigationTargetDiffers,
                entity.Type.Name, name, actual.Name, target.Name));
    }

    private static string GetPath(LambdaExpression selector, string? parameter)
    {
        ArgumentNullException.ThrowIfNull(selector, parameter);
        return PropertySelector.GetPath(selector)
            ?? throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SelectorInvalid, typeof(TEntity).Name));
    }

    private sealed class DebugView
    {
        private readonly OrmEntityBuilder<TEntity, TRelationship> _builder;

        public DebugView(OrmEntityBuilder<TEntity, TRelationship> builder)
        {
            _builder = builder;
        }

        public IOrmEntityType Entity => _builder.Entity;
    }
}
