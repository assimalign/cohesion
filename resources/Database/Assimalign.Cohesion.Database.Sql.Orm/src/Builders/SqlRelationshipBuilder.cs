using System;
using System.Diagnostics;
using System.Globalization;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Sql.Orm;

/// <summary>
/// Names the foreign key or the join table of a relationship.
/// </summary>
[DebuggerDisplay("SqlRelationshipBuilder")]
[DebuggerTypeProxy(typeof(SqlRelationshipBuilder.DebugView))]
public sealed class SqlRelationshipBuilder
{
    private readonly SqlModelBuilder _model;
    private readonly IOrmEntityNavigation _navigation;
    private readonly Action<string, Type?> _setName;

    internal SqlRelationshipBuilder(SqlModelBuilder model, IOrmEntityNavigation navigation, Action<string, Type?> setName)
    {
        _model = model;
        _navigation = navigation;
        _setName = setName;
    }

    /// <summary>
    /// Names the foreign key column.
    /// </summary>
    /// <remarks>
    /// By default the reference is the stored property named after the relationship or the related entity,
    /// or else a column of its own named after the relationship. The name of a direct stored property
    /// selects that property's column, even when it has been renamed. Property names are matched without regard to case.
    /// A one-to-one relationship between two classes requires <see cref="HasForeignKey{TDependent}"/>.
    /// </remarks>
    /// <param name="column">The column or stored property name.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="column"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The relationship is many-to-many or one-to-one between different classes, or the model is already built.</exception>
    public SqlRelationshipBuilder HasForeignKey(string column)
        => SetForeignKey(column, null);

    /// <summary>
    /// Names the foreign key column and the class that holds the reference.
    /// </summary>
    /// <remarks>
    /// By default the reference is the stored property named after the relationship or the related entity,
    /// or else a column of its own named after the relationship. The name of a direct stored property
    /// selects that property's column, even when it has been renamed. Property names are matched without regard to case.
    /// Two classes in a one-to-one relationship can share the rows of one table when the key of one is the foreign key
    /// to the other, as in <c>HasForeignKey&lt;ProfileEntity&gt;("Id")</c>.
    /// See <see cref="OrmRelationshipBuilder{TEntity, TRelated, TRelationship}.WithOne"/> for how the build chooses the dependent class.
    /// </remarks>
    /// <typeparam name="TDependent">The class that holds the reference.</typeparam>
    /// <param name="column">The column or stored property name.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="column"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The class cannot hold this reference, the relationship is many-to-many, or the model is already built.</exception>
    public SqlRelationshipBuilder HasForeignKey<TDependent>(string column) where TDependent : class
        => SetForeignKey(column, typeof(TDependent));

    /// <summary>
    /// Names the join table.
    /// </summary>
    /// <param name="table">The table name to use.</param>
    /// <param name="schema">
    /// The schema of the table, or <see langword="null"/> for the one that both entities are in. When they are in different ones,
    /// it is the default schema of the model.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="table"/> is null.</exception>
    /// <exception cref="ArgumentException">A name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The relationship is not many-to-many or the model is already built.</exception>
    public SqlRelationshipBuilder HasJoinTable(string table, string? schema = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        if (schema is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        }

        if (!SqlModelBuilder.IsManyToMany(_navigation))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.JoinTableOnForeignKey,
                _navigation.Source.Type.Name, _navigation.Target.Type.Name));
        }

        _setName(table, null);
        _model.SetSchema(_navigation, schema);
        return this;
    }

    private SqlRelationshipBuilder SetForeignKey(string column, Type? dependent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        if (SqlModelBuilder.IsManyToMany(_navigation))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ForeignKeyOnManyToMany,
                _navigation.Source.Type.Name, _navigation.Target.Type.Name));
        }

        if (dependent is null && !_navigation.IsCollection && !_navigation.Inverse.IsCollection && _navigation.Source != _navigation.Target)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DependentMissing,
                _navigation.Source.Type.Name, _navigation.Target.Type.Name, column));
        }

        _setName(column, dependent);
        return this;
    }

    private sealed class DebugView
    {
        public DebugView(SqlRelationshipBuilder builder)
        {
            _ = builder;
        }
    }
}
