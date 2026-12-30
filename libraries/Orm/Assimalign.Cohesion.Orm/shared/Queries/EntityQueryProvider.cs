using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Reads the calls of LINQ on a set into the steps that the translators of the databases know.
/// </summary>
internal sealed class EntityQueryProvider : IOrmQueryProvider
{
    private readonly Func<EntityQueryProvider, Expression, IQueryable> _createSet;

    public EntityQueryProvider(UnitOfWork work, EntityMap map, Func<EntityQueryProvider, Expression, IQueryable> createSet)
    {
        Work = work;
        Map = map;
        _createSet = createSet;
    }

    public UnitOfWork Work { get; }

    public EntityMap Map { get; }

    /// <summary>
    /// Creates the exception for a call that waits for the results, because the clients of the databases cannot block.
    /// </summary>
    /// <returns>The exception.</returns>
    public static NotSupportedException RefuseBlocking() => new(ErrorMessages.QueryBlocks);

    public IQueryable<TElement> CreateQuery<TElement>(Expression expression)
    {
        // This refuses a call without a translation in the line that makes it.
        List<QueryStep> steps = Read(expression);
        return typeof(TElement) == Map.Accessor.Type && !steps.Any(step => step is QueryStep.Select)
            ? (IQueryable<TElement>)_createSet(this, expression) : new EntityQuery<TElement>(this, expression);
    }

    public IQueryable CreateQuery(Expression expression) => throw QueryTranslator.NotSupported(expression);

    public object? Execute(Expression expression) => throw RefuseBlocking();

    public TResult Execute<TResult>(Expression expression) => throw RefuseBlocking();

    public ValueTask<List<T>> QueryAsync<T>(Expression expression, CancellationToken cancellationToken = default)
        => Work.QueryAsync<T>(Map, Read(expression), cancellationToken);

    /// <summary>
    /// Looks for an entity among the results of a query.
    /// </summary>
    /// <typeparam name="T">The entity class.</typeparam>
    /// <param name="expression">The query.</param>
    /// <param name="key">The key of the entity.</param>
    /// <param name="cancellationToken">The token to stop with.</param>
    /// <returns>The entity, or nothing.</returns>
    public ValueTask<List<T>> FindAsync<T>(Expression expression, EntityKey key, CancellationToken cancellationToken)
        => Work.QueryAsync<T>(Map, [.. Read(expression), new QueryStep.Find(key)], cancellationToken);

    public async ValueTask<TResult> ExecuteAsync<TResult>(Expression expression, CancellationToken cancellationToken = default)
    {
        if (expression is not MethodCallExpression { Arguments: [var query] } call || call.Method.DeclaringType != typeof(Queryable))
        {
            throw QueryTranslator.NotSupported(expression);
        }

        List<QueryStep> steps = Read(query);
        QueryStep first = new QueryStep.Take(Expression.Constant(1));
        return call.Method.Name switch
        {
            nameof(Queryable.Count) => (TResult)(object)checked((int)await Work.CountAsync(Map, steps, cancellationToken).ConfigureAwait(false)),
            nameof(Queryable.Any) => (TResult)(object)(await Work.CountAsync(Map, [.. steps, first], cancellationToken).ConfigureAwait(false) > 0),
            nameof(Queryable.FirstOrDefault) => (await Work.QueryAsync<TResult>(Map, [.. steps, first], cancellationToken).ConfigureAwait(false)).FirstOrDefault()!,
            _ => throw QueryTranslator.NotSupported(expression)
        };
    }

    /// <summary>
    /// Adds a relationship to load.
    /// </summary>
    /// <param name="expression">The query.</param>
    /// <param name="path">The relationships that lead to the entity with the wanted one.</param>
    /// <param name="navigation">The property, and the calls on it.</param>
    /// <returns>The query with the relationship.</returns>
    /// <exception cref="ArgumentException"><paramref name="navigation"/> selects something else, or the query already filters the list.</exception>
    public IncludeExpression Include(Expression expression, EntityLink[] path, LambdaExpression navigation)
    {
        ParameterExpression owner = navigation.Parameters[0];
        Expression property = navigation.Body;
        Stack<QueryStep> filter = [];
        while (property is MethodCallExpression { Arguments: [var list, var argument] } call && call.Method.DeclaringType == typeof(Enumerable)
            && GetStep(call.Method.Name, argument) is { } step and not QueryStep.Select)
        {
            if (ExpressionFinder.Contains(argument, part => part == owner))
            {
                throw Refuse(ErrorMessages.IncludeFilterUsesEntity, navigation.Body, owner);
            }

            filter.Push(step);
            property = list;
        }

        EntityMap map = path is [.., var last] ? last.Target : Map;
        foreach (string name in (PropertySelector.GetPath(property, owner) ?? string.Empty).Split('.'))
        {
            EntityLink link = map.FindLink(name) ?? throw Refuse(ErrorMessages.IncludeNotSupported, navigation.Body, map.Accessor.Type.Name);
            path = [.. path, link];
            map = link.Target;
        }

        if (filter.Count > 0 && Read(expression).Any(step => step is QueryStep.Include { Filter.Count: > 0 } other && other.Path.SequenceEqual(path)))
        {
            throw Refuse(ErrorMessages.IncludeFilterRepeated, path[^1]);
        }

        return new IncludeExpression(expression, new QueryStep.Include(path, [.. filter]));

        static ArgumentException Refuse(string message, params object[] values)
            => new(string.Format(CultureInfo.CurrentCulture, message, values), nameof(navigation));
    }

    // The last call is the outermost one, and a set is the constant below all of them.
    private static List<QueryStep> Read(Expression expression)
    {
        List<QueryStep> steps = [];
        while (expression is not ConstantExpression)
        {
            (Expression query, QueryStep step) = expression switch
            {
                IncludeExpression include => (include.Source, include.Step),
                MethodCallExpression { Arguments: [var source, var argument] } call when call.Method.DeclaringType == typeof(Queryable)
                    && GetStep(call.Method.Name, argument is UnaryExpression { NodeType: ExpressionType.Quote } quote ? quote.Operand : argument) is { } found
                    => (source, found),
                _ => throw QueryTranslator.NotSupported(expression)
            };
            if (step is QueryStep.Skip { Count: ConstantExpression { Value: < 0 } } or QueryStep.Take { Count: ConstantExpression { Value: < 0 } })
            {
                throw new ArgumentOutOfRangeException("count");
            }

            steps.Add(step);
            expression = query;
        }

        steps.Reverse();
        return steps;
    }

    private static QueryStep? GetStep(string name, Expression argument) => (name, argument) switch
    {
        (nameof(Queryable.Where), LambdaExpression { Parameters.Count: 1 } predicate) => new QueryStep.Where(predicate),
        (nameof(Queryable.OrderBy), LambdaExpression key) => new QueryStep.OrderBy(key, IsDescending: false, IsFirst: true),
        (nameof(Queryable.OrderByDescending), LambdaExpression key) => new QueryStep.OrderBy(key, IsDescending: true, IsFirst: true),
        (nameof(Queryable.ThenBy), LambdaExpression key) => new QueryStep.OrderBy(key, IsDescending: false, IsFirst: false),
        (nameof(Queryable.ThenByDescending), LambdaExpression key) => new QueryStep.OrderBy(key, IsDescending: true, IsFirst: false),
        (nameof(Queryable.Skip), _) => new QueryStep.Skip(argument),
        (nameof(Queryable.Take), _) when argument.Type == typeof(int) => new QueryStep.Take(argument),
        (nameof(Queryable.Select), LambdaExpression { Parameters.Count: 1 } selector) => new QueryStep.Select(selector),
        _ => null
    };
}
