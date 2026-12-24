using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Translates a query, or the nested query of an <c>Include</c>, and reads its rows.
/// </summary>
internal sealed class SqlQueryPart
{
    /// <summary>
    /// Translates a query.
    /// </summary>
    /// <param name="statement">The statement for all parts.</param>
    /// <param name="map">The entity class.</param>
    /// <param name="steps">The calls on the query.</param>
    public SqlQueryPart(SqlStatement statement, EntityMap map, IReadOnlyList<QueryStep> steps)
    {
        SqlSelect select = new(statement);
        Item = Expression.Parameter(map.Accessor.Type, "entity");
        Shape = Item;
        Items = new SqlTranslator(select);
        Items.Rows.Add((Item, EntitySource.Create(select, map), other => EntitySource.Create(other.Select, map)));
        Translate(steps);
    }

    /// <summary>
    /// Translates the nested query of an <c>Include</c>.
    /// </summary>
    /// <param name="parent">The part with the entities that have the relationship.</param>
    /// <param name="parentName">The name of its table expression.</param>
    /// <param name="include">The relationship and the calls on the nested query.</param>
    public SqlQueryPart(SqlQueryPart parent, string parentName, QueryStep.Include include)
    {
        Parent = parent;
        Link = include.Link;
        EntityMap map = Link.Target;
        SqlSelect select = new(parent.Select.Statement);
        string[] keys = [.. Link.SourceSlots.Select(slot => $"{parentName}.c{parent.Columns[slot]}")];
        string parents = select.AddSource($"(SELECT DISTINCT {string.Join(", ", keys.Select((key, i) => $"{key} AS k{i}"))} FROM {parentName}"
            + $" WHERE {string.Join(" AND ", keys.Select(key => $"{key} IS NOT NULL"))})");
        select.Keys = [.. keys.Select((_, i) => $"{parents}.k{i}")];
        Item = Expression.Parameter(map.Accessor.Type, "entity");
        Shape = Item;
        Items = new SqlTranslator(select);
        Items.Rows.Add((Item, EntitySource.Create(select, Link, select.Keys).Rows, other => EntitySource.Create(other.Select, map)));
        foreach (string key in select.Keys)
        {
            select.AddColumn(key);
        }

        Translate(include.Steps);
    }

    public SqlQueryPart? Parent { get; }

    public EntityLink? Link { get; }

    /// <summary>
    /// Gets the parameter for the entity, which all expressions share.
    /// </summary>
    public ParameterExpression Item { get; }

    /// <summary>
    /// Gets the expression for a result, which is the entity itself without a <c>Select</c>.
    /// </summary>
    public Expression Shape { get; private set; }

    public SqlTranslator Items { get; private set; }

    public SqlSelect Select => Items.Select;

    public List<QueryStep.Include> Includes { get; } = [];

    /// <summary>
    /// Gets the columns with the entity, or none when a <c>Select</c> does not return it.
    /// </summary>
    public IReadOnlyList<int> Columns { get; private set; } = [];

    /// <summary>
    /// Gets the column with the position of a row, which comes last.
    /// </summary>
    public int Position { get; private set; }

    /// <summary>
    /// Gets or sets the place of the first column in the rows of the statement.
    /// </summary>
    public int Offset { get; set; }

    /// <summary>
    /// Gets the functions that read the values of a result.
    /// </summary>
    public List<Func<SqlRow, UnitOfWork, object?>> Values { get; } = [];

    public Func<object?[], object?>? Create { get; private set; }

    /// <summary>
    /// Gets the entities in the order of their rows, with the values that the rows have for them.
    /// </summary>
    public List<(EntityEntry Entry, object?[] Row)> Loaded { get; } = [];

    /// <summary>
    /// Reads one result.
    /// </summary>
    /// <param name="row">A row of this part.</param>
    /// <param name="work">The entities of the context.</param>
    /// <returns>The result.</returns>
    public object? Read(SqlRow row, UnitOfWork work)
    {
        object?[] values = [.. Values.Select(value => value(row, work))];
        return Create is null ? values[0] : Create(values);
    }

    /// <summary>
    /// Reads the values of the parent that lead to a row.
    /// </summary>
    /// <param name="row">A row of this part.</param>
    /// <returns>The values as a key.</returns>
    public EntityKey ReadKey(SqlRow row)
    {
        object?[] values = [.. Link!.SourceSlots.Select((slot, i) => ReadValue(row, i, Link.Source.Slots[slot].Mapping.Stored, Link))];
        return EntityKey.Create(values, [.. values.Select((_, i) => i)])!.Value;
    }

    /// <summary>
    /// Gives each row its position, because a statement for several parts returns their rows in any order.
    /// </summary>
    public void Number()
    {
        if (Select.HasPage)
        {
            Nest(keepsColumns: true);
        }

        Position = Select.AddColumn(Select.GetNumber());
        Select.Order.Clear();
    }

    private void Translate(IReadOnlyList<QueryStep> steps)
    {
        foreach (QueryStep step in steps)
        {
            if (Select.HasPage && step is QueryStep.Where or QueryStep.OrderBy)
            {
                Nest(keepsColumns: false);
            }

            switch (step)
            {
                case QueryStep.Find find:
                    EntitySource source = Items.Rows[0].Source;
                    Select.Conditions.AddRange(source.Map.Key.Zip(find.Key.Parts, (slot, part)
                        => $"{source.GetColumn(slot)} = {Select.Statement.AddParameter(source.Map.Slots[slot].Mapping.Stored.ToSent(part))}"));
                    break;

                case QueryStep.Where where:
                    Items.AddCondition(ExpressionSubstitution.Apply(where.Predicate, Shape));
                    break;

                case QueryStep.OrderBy order:
                    if (order.IsFirst)
                    {
                        Select.Order.Clear();
                    }

                    Expression key = ExpressionSubstitution.Apply(order.Key, Shape);
                    if (!Items.TryEvaluate(key, out _))
                    {
                        Select.Order.Add((Items.TranslateValue(key).Operand, order.IsDescending));
                    }

                    break;

                case QueryStep.Skip { Count: var count }:
                    Select.Skip += count;
                    Select.Take = Select.Take is { } rest ? Math.Max(0, rest - count) : null;
                    break;

                case QueryStep.Take { Count: var count }:
                    Select.Take = Math.Min(Select.Take ?? count, count);
                    break;

                case QueryStep.Select select:
                    Shape = ExpressionSubstitution.Apply(select.Selector, Shape);
                    break;

                case QueryStep.Include include:
                    Includes.Add(include);
                    break;
            }
        }

        SqlProjection projection = new(this);
        Expression result = projection.Translate(Shape);
        if (Values.Count != 1 || !projection.IsValue(result))
        {
            Create = Expression.Lambda<Func<object?[], object?>>(Expression.Convert(result, typeof(object)), projection.Values)
                .Compile(preferInterpretation: true);
        }
    }

    // Continues with the rows of the page, which a further condition or order must not change.
    private void Nest(bool keepsColumns)
    {
        int count = Select.Columns.Count;
        SqlSelect outer = Select.Nest();
        (ParameterExpression item, EntitySource inner, var copy) = Items.Rows[0];
        Items = new SqlTranslator(outer);
        Items.Rows.Add((item, new EntitySource(outer, inner.Map, slot => outer.Import(inner.GetColumn(slot))), copy));
        for (int i = 0; i < (keepsColumns ? count : outer.Keys.Count); i++)
        {
            outer.Columns.Add($"t0.c{i}");
        }
    }

    /// <summary>
    /// Adds the values of an entity.
    /// </summary>
    /// <param name="source">The entity.</param>
    /// <param name="isItem">Whether this is the entity that the query is for.</param>
    /// <returns>A function that reads the entity.</returns>
    public Func<SqlRow, UnitOfWork, object?> AddEntity(EntitySource source, bool isItem)
    {
        EntityMap map = source.Map;
        int[] columns = [.. Enumerable.Range(0, map.Slots.Count).Select(slot => Select.AddColumn(source.GetColumn(slot)))];
        if (isItem)
        {
            Columns = columns;
        }

        return (row, work) =>
        {
            object?[] values = new object?[columns.Length];
            EntitySlot? missing = null;
            for (int i = 0; i < values.Length; i++)
            {
                EntitySlot slot = map.Slots[i];
                values[i] = ReadValue(row, columns[i], slot.Mapping.Stored, slot);
                missing ??= values[i] is null && slot.IsRequired ? slot : null;
            }

            if (EntityKey.Create(values, map.Key) is not { } key)
            {
                return null;
            }

            if (missing is not null)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RequiredValueNotStored,
                    missing, missing.Column, missing.Table.Name));
            }

            EntityEntry entry = work.Load(map, key, values);
            if (isItem)
            {
                Loaded.Add((entry, values));
            }

            return entry.Entity;
        };
    }

    /// <summary>
    /// Reads a value.
    /// </summary>
    /// <param name="row">A row of this part.</param>
    /// <param name="column">The column in this part.</param>
    /// <param name="type">The stored type.</param>
    /// <param name="path">What names the value in an error message.</param>
    /// <returns>The stored value.</returns>
    public object? ReadValue(SqlRow row, int column, StoredType type, object path)
    {
        object? cell = row[Offset + column];
        return type.TryRead(cell, out object? value) ? value : throw new InvalidOperationException(string.Format(
            CultureInfo.CurrentCulture, ErrorMessages.StoredValueInvalid, path, type.Type.Name, cell is Array ? nameof(Array) : cell?.GetType().Name));
    }
}
