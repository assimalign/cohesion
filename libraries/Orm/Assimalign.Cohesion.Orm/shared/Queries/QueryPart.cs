using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Translates a query, or what it includes of a relationship, and reads the rows. Each database adds how it finds the
/// related entities, and what a row has of an entity.
/// </summary>
internal sealed partial class QueryPart
{
    /// <summary>
    /// Translates a query.
    /// </summary>
    /// <param name="statement">The statement for all parts.</param>
    /// <param name="map">The entity class.</param>
    /// <param name="steps">The calls on the query.</param>
    public QueryPart(QueryStatement statement, EntityMap map, IReadOnlyList<QueryStep> steps)
        : this(EntitySource.Create(new QuerySelect(statement), map), steps)
    {
    }

    /// <summary>
    /// Translates what a query includes of a relationship.
    /// </summary>
    /// <param name="index">The position of this part in the statement.</param>
    /// <param name="parent">The part with the entities that have the relationship.</param>
    /// <param name="link">The relationship.</param>
    /// <param name="steps">The calls on the related entities.</param>
    public QueryPart(int index, QueryPart parent, EntityLink link, IReadOnlyList<QueryStep> steps)
        : this(AddRelated(parent, link), steps, index, parent, link)
    {
    }

    private QueryPart(EntitySource source, IReadOnlyList<QueryStep> steps, int index = 0, QueryPart? parent = null, EntityLink? link = null)
    {
        Index = index;
        Parent = parent;
        Link = link;
        Item = Expression.Parameter(source.Map.Accessor.Type, "entity");
        Shape = Item;
        Items = new QueryTranslator(source.Select);
        Items.Rows.Add((Item, source, other => EntitySource.Create(other.Select, source.Map)));
        Translate(steps);
    }

    /// <summary>
    /// Gets the position of this part in the statement.
    /// </summary>
    public int Index { get; }

    public QueryPart? Parent { get; }

    public EntityLink? Link { get; }

    /// <summary>
    /// Gets the parameter for the entity, which all expressions share.
    /// </summary>
    public ParameterExpression Item { get; }

    /// <summary>
    /// Gets the expression for a result, which is the entity itself without a <c>Select</c>.
    /// </summary>
    public Expression Shape { get; private set; }

    public QueryTranslator Items { get; private set; }

    public QuerySelect Select => Items.Select;

    /// <summary>
    /// Gets the relationships to load with the entity, each with the calls on the related entities.
    /// </summary>
    public OrderedDictionary<EntityLink, List<QueryStep>> Includes { get; } = [];

    /// <summary>
    /// Gets whether the results have the entity, which they do not have after some calls of <c>Select</c>.
    /// </summary>
    public bool HasEntity { get; private set; }

    /// <summary>
    /// Gets the functions that read the values of a result.
    /// </summary>
    public List<Func<QueryRow, UnitOfWork, object?>> Values { get; } = [];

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
    public object? Read(QueryRow row, UnitOfWork work)
    {
        object?[] values = [.. Values.Select(value => value(row, work))];
        return Create is null ? values[0] : Create(values);
    }

    /// <summary>
    /// Reads the key that leads from the parent to a row.
    /// </summary>
    /// <param name="row">A row of this part.</param>
    /// <returns>The key, or <see langword="null"/> when the row leads to no entity.</returns>
    public partial EntityKey? ReadKey(QueryRow row);

    /// <summary>
    /// Adds the values of an entity.
    /// </summary>
    /// <param name="source">The entity.</param>
    /// <param name="isItem">Whether this is the entity that the query is for.</param>
    /// <returns>A function that reads the entity.</returns>
    public Func<QueryRow, UnitOfWork, object?> AddEntity(EntitySource source, bool isItem)
    {
        HasEntity |= isItem;
        Func<QueryRow, (EntityMap Map, object?[] Values)?> read = AddValues(source, isItem);
        return (row, work) =>
        {
            if (read(row) is not (var map, var values) || EntityKey.Create(values, map.Key) is not { } key)
            {
                return null;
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
    /// Finds the entities that a relationship leads to.
    /// </summary>
    /// <param name="parent">The part with the entities that have the relationship.</param>
    /// <param name="link">The relationship.</param>
    /// <returns>The related entities.</returns>
    private static partial EntitySource AddRelated(QueryPart parent, EntityLink link);

    /// <summary>
    /// Adds what a row needs to have for an entity.
    /// </summary>
    /// <param name="source">The entity.</param>
    /// <param name="isItem">Whether this is the entity that the query is for.</param>
    /// <returns>A function that reads the class and the stored values, or <see langword="null"/> for a row without the entity.</returns>
    private partial Func<QueryRow, (EntityMap Map, object?[] Values)?> AddValues(EntitySource source, bool isItem);

    /// <summary>
    /// Continues with the rows of the page, which a further condition or order must not change.
    /// </summary>
    private partial void ClosePage();

    private void Translate(IReadOnlyList<QueryStep> steps)
    {
        List<Expression> conditions = [];
        List<(Expression Key, bool IsDescending)> order = [];
        foreach (QueryStep step in steps)
        {
            if (Select.HasPage && step is QueryStep.Where or QueryStep.OrderBy or QueryStep.Find)
            {
                ClosePage();
            }

            switch (step)
            {
                case QueryStep.Find find:
                    Items.AddKey(find.Key);
                    break;

                case QueryStep.Where where:
                    conditions.Add(ExpressionSubstitution.Apply(where.Predicate, Shape));
                    break;

                case QueryStep.OrderBy orderBy:
                    if (orderBy.IsFirst)
                    {
                        order.Clear();
                        Select.Order.Clear();
                    }

                    order.Add((ExpressionSubstitution.Apply(orderBy.Key, Shape), orderBy.IsDescending));
                    break;

                case QueryStep.Skip skip:
                    AddRows();
                    int skipped = GetCount(skip.Count);
                    Select.Skip += skipped;
                    Select.Take = Select.Take is { } rest ? Math.Max(0, rest - skipped) : null;
                    break;

                case QueryStep.Take take:
                    AddRows();
                    int taken = GetCount(take.Count);
                    Select.Take = Math.Min(Select.Take ?? taken, taken);
                    break;

                case QueryStep.Select select:
                    Shape = ExpressionSubstitution.Apply(select.Selector, Shape);
                    break;

                case QueryStep.Include { Path: var path, Filter: var filter }:
                    // A relationship is loaded once, with everything that the query includes below it.
                    if (!Includes.TryGetValue(path[0], out List<QueryStep>? related))
                    {
                        Includes.Add(path[0], related = []);
                    }

                    related.AddRange(path.Length == 1 ? filter : [new QueryStep.Include(path[1..], filter)]);
                    break;

                case QueryStep.CountResults:
                    AddRows();
                    Select.Order.Clear();
                    if (Select.HasPage)
                    {
                        ClosePage();
                    }

                    int count = Select.AddColumn("COUNT(*)");
                    Values.Add((row, _) => row.Read(count, StoredType.Find(typeof(long))!, nameof(QueryStep.CountResults)));
                    return;
            }
        }

        AddRows();
        QueryProjection projection = new(this);
        Expression result = projection.Translate(Shape);
        if (Values.Count != 1 || !projection.IsValue(result))
        {
            Create = Expression.Lambda<Func<object?[], object?>>(Expression.Convert(result, typeof(object)), projection.Values)
                .Compile(preferInterpretation: true);
        }

        // All conditions come before the order, which can need related entities too.
        void AddRows()
        {
            Items.AddConditions(conditions);
            foreach ((Expression key, bool isDescending) in order)
            {
                if (!Items.TryEvaluate(key, out _))
                {
                    Select.Order.Add((Items.TranslateOrder(key).OrderText, isDescending));
                }
            }

            conditions.Clear();
            order.Clear();
        }
    }

    // As in C#, a negative number skips or takes nothing.
    private static int GetCount(Expression count) => Math.Max(0, (int)QueryTranslator.Evaluate(count)!);
}
