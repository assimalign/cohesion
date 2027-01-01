using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Sql.Orm;

/// <summary>
/// Declares one entity of a SQL model.
/// </summary>
/// <typeparam name="TEntity">The entity class.</typeparam>
public sealed class SqlTableBuilder<TEntity> : OrmEntityBuilder<TEntity, SqlRelationshipBuilder>
    where TEntity : class, IOrmEntity<TEntity>
{
    private readonly SqlModelBuilder _model;

    internal SqlTableBuilder(SqlModelBuilder model, string? name)
        : base(model, name, (navigation, setName) => new SqlRelationshipBuilder(model, navigation, setName))
    {
        _model = model;
    }

    /// <summary>
    /// Selects the schema of the entity's table.
    /// </summary>
    /// <remarks>
    /// It replaces the one from <see cref="SqlModelBuilder.HasDefaultSchema"/>, also for the entity's second tables.
    /// </remarks>
    /// <param name="schema">The name of the schema in the database.</param>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public void HasSchema(string schema)
    {
        _model.CheckMutable();
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        _model.SetSchema(Entity, schema);
    }

    /// <summary>
    /// Maps selected values to another table that shares the entity's key.
    /// </summary>
    /// <remarks>
    /// When a value object spans several columns and is selected on its own, the column names omit its path.
    /// All other selections keep the full names they would have in the entity's own table.
    /// Every table of the entity has its key. The key columns in this table are named like a foreign key to
    /// the entity, as in <c>UserId</c>, unless <see cref="SqlSplitTableBuilder.HasKey"/> names them.
    /// </remarks>
    /// <param name="name">The name of the other table.</param>
    /// <param name="members">Stored members, members of value objects or whole value objects.</param>
    /// <returns>The builder for naming the key columns of the second table.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/>, <paramref name="members"/> or a selector is null.</exception>
    /// <exception cref="ArgumentException">
    /// The name is empty or white space, no selector is given, a selector does not select a stored property,
    /// or a value is selected twice in this call or across calls to <c>SplitToTable</c>.
    /// </exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public SqlSplitTableBuilder SplitToTable(string name, params Expression<Func<TEntity, object?>>[] members)
    {
        _model.CheckMutable();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(members);
        string entity = typeof(TEntity).Name;
        if (members.Length == 0)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitMembersMissing, entity, name), nameof(members));
        }

        HashSet<IOrmEntityMember> selected = [];
        foreach (IOrmEntityMember value in members.SelectMany(member => GetValues(member, nameof(members))))
        {
            var previous = _model.GetSplitTables(Entity).FirstOrDefault(table => table.Values.Contains(value));
            if (previous is not null || !selected.Add(value))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitMemberRepeated,
                    entity, value.Name, previous?.Name ?? name), nameof(members));
            }
        }

        // Only a value object selected as a whole can drop its prefix from the column names.
        string? singleSelection = members is [var only] ? PropertySelector.GetPath(only) : null;
        SqlSplitTableBuilder split = new(_model, name, [.. Entity.Values.Where(selected.Contains)], singleSelection);
        _model.AddSplitTable(Entity, split);
        return split;
    }

    /// <summary>
    /// Sets the SQL type of the column a property maps to.
    /// </summary>
    /// <param name="member">The property, or one member of the value object it holds.</param>
    /// <param name="sqlType">The SQL type, such as <c>VARCHAR(200)</c>.</param>
    /// <returns>The builder for naming the column.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="member"/> or <paramref name="sqlType"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="member"/> does not select one stored value of this entity, or <paramref name="sqlType"/> is empty or white space.
    /// </exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public OrmMemberBuilder Column(Expression<Func<TEntity, object?>> member, string sqlType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sqlType);
        OrmMemberBuilder column = Member(member);
        _model.SetColumnType(GetValues(member)[0], sqlType);
        return column;
    }
}
