using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Collects the calls on a query for entities, which can load their relationships.
/// </summary>
/// <typeparam name="T">The entity class.</typeparam>
internal class NavigationQuery<T> : Query<T>, IOrmNavigationQuery<T>
{
    public NavigationQuery(UnitOfWork work, EntityMap map, IReadOnlyList<QueryStep> steps)
        : base(work, map, steps)
    {
    }

    public IOrmNavigationQuery<T, TNavigation> Include<TNavigation>(Expression<Func<T, TNavigation?>> navigation)
        where TNavigation : class, IOrmEntity<TNavigation>
        => AddInclude<TNavigation>([], navigation);

    public IOrmNavigationQuery<T, TNavigation> Include<TNavigation>(Expression<Func<T, IEnumerable<TNavigation>?>> navigation)
        where TNavigation : class, IOrmEntity<TNavigation>
        => AddInclude<TNavigation>([], navigation);

    public new IOrmNavigationQuery<T> Where(Expression<Func<T, bool>> predicate) => (NavigationQuery<T>)base.Where(predicate);

    public new IOrmNavigationQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> key) => (NavigationQuery<T>)base.OrderBy(key);

    public new IOrmNavigationQuery<T> OrderByDescending<TKey>(Expression<Func<T, TKey>> key) => (NavigationQuery<T>)base.OrderByDescending(key);

    public new IOrmNavigationQuery<T> ThenBy<TKey>(Expression<Func<T, TKey>> key) => (NavigationQuery<T>)base.ThenBy(key);

    public new IOrmNavigationQuery<T> ThenByDescending<TKey>(Expression<Func<T, TKey>> key) => (NavigationQuery<T>)base.ThenByDescending(key);

    public new IOrmNavigationQuery<T> Skip(int count) => (NavigationQuery<T>)base.Skip(count);

    public new IOrmNavigationQuery<T> Take(int count) => (NavigationQuery<T>)base.Take(count);

    protected sealed override NavigationQuery<T> Continue(QueryStep step) => new(Work, Map, [.. Steps, step]);

    /// <summary>
    /// Loads a relationship of the entity, or of one that the query loads with it.
    /// </summary>
    /// <typeparam name="TNavigation">The class of the related entities.</typeparam>
    /// <param name="path">The relationships that lead to the entity with the wanted one.</param>
    /// <param name="navigation">The property, and the calls on it.</param>
    /// <returns>The query that goes on with the related entities.</returns>
    protected NavigationQuery<T, TNavigation> AddInclude<TNavigation>(EntityLink[] path, LambdaExpression navigation)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        ParameterExpression owner = navigation.Parameters[0];
        Expression property = navigation.Body;
        Stack<QueryStep> filter = [];
        while (property is MethodCallExpression { Arguments: [var list, var argument] } call && GetStep(call.Method, argument) is { } step)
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

        if (filter.Count > 0 && Steps.Any(step => step is QueryStep.Include { Filter.Count: > 0 } other && other.Path.SequenceEqual(path)))
        {
            throw Refuse(ErrorMessages.IncludeFilterRepeated, path[^1]);
        }

        return new NavigationQuery<T, TNavigation>(Work, Map, [.. Steps, new QueryStep.Include(path, [.. filter])]);

        static ArgumentException Refuse(string message, params object[] values)
            => new(string.Format(CultureInfo.CurrentCulture, message, values), nameof(navigation));
    }

    private static QueryStep? GetStep(MethodInfo method, Expression argument) => method.DeclaringType != typeof(Enumerable) ? null : (method.Name, argument) switch
    {
        (nameof(Enumerable.Where), LambdaExpression { Parameters.Count: 1 } predicate) => new QueryStep.Where(predicate),
        (nameof(Enumerable.OrderBy), LambdaExpression key) => new QueryStep.OrderBy(key, IsDescending: false, IsFirst: true),
        (nameof(Enumerable.OrderByDescending), LambdaExpression key) => new QueryStep.OrderBy(key, IsDescending: true, IsFirst: true),
        (nameof(Enumerable.ThenBy), LambdaExpression key) => new QueryStep.OrderBy(key, IsDescending: false, IsFirst: false),
        (nameof(Enumerable.ThenByDescending), LambdaExpression key) => new QueryStep.OrderBy(key, IsDescending: true, IsFirst: false),
        (nameof(Enumerable.Skip), _) => new QueryStep.Skip(argument),
        (nameof(Enumerable.Take), _) when argument.Type == typeof(int) => new QueryStep.Take(argument),
        _ => null
    };
}
