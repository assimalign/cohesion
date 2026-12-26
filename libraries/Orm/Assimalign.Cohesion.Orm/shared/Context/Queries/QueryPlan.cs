using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Is one statement for a query and everything it includes. Each database adds the text and how it finds the parts again.
/// </summary>
/// <remarks>
/// The rows of the query and of each list that it includes are parts of a <c>UNION ALL</c>. A join instead would repeat each
/// entity for every item of its lists.
/// </remarks>
internal sealed partial class QueryPlan
{
    public QueryPlan(EntityMap map, IReadOnlyList<QueryStep> steps)
    {
        Add(new QueryPart(Statement, map, steps));
        Text = GetText();
    }

    public QueryStatement Statement { get; } = new();

    /// <summary>
    /// Gets the parts, each after the one with its parents.
    /// </summary>
    public List<QueryPart> Parts { get; } = [];

    public string Text { get; }

    /// <summary>
    /// Creates the results.
    /// </summary>
    /// <typeparam name="T">The type of a result.</typeparam>
    /// <param name="rows">Gets the rows of a part in their order.</param>
    /// <param name="work">The entities of the context.</param>
    /// <returns>The results in their order.</returns>
    public List<T> Read<T>(Func<QueryPart, IEnumerable<QueryRow>> rows, UnitOfWork work)
    {
        List<T> results = [.. rows(Parts[0]).Select(row => (T)Parts[0].Read(row, work)!)];
        foreach (QueryPart part in Parts.Skip(1))
        {
            EntityLink link = part.Link!;
            (EntityEntry Entry, EntityKey? Key)[] parents = [.. part.Parent!.Loaded.DistinctBy(parent => parent.Entry)
                .Select(parent => (parent.Entry, parent.Entry.Map.GetLink(link.Navigation).GetSourceKey(parent.Row)))];
            Dictionary<EntityKey, List<object>> groups = [];
            foreach ((_, EntityKey? key) in parents)
            {
                if (key is { } known)
                {
                    groups.TryAdd(known, []);
                }
            }

            foreach (QueryRow row in rows(part))
            {
                // A database can return more rows than the parents need, and one related entity several times.
                if (part.ReadKey(row) is { } key && groups.TryGetValue(key, out List<object>? group) && !(link.IsOnSource && group.Count > 0)
                    && part.Read(row, work) is { } related && (link.IsCollection || !group.Contains(related, ReferenceEqualityComparer.Instance)))
                {
                    group.Add(related);
                }
            }

            foreach ((EntityEntry parent, EntityKey? key) in parents)
            {
                Relate(link, parent, key is { } known ? groups[known] : [], work);
            }
        }

        return results;
    }

    private static void Relate(EntityLink link, EntityEntry parent, List<object> related, UnitOfWork work)
    {
        if (!link.IsCollection && related.Count > 1)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RelatedRowRepeated,
                link, related.Count, link.Target.Place));
        }

        work.Relate(parent, link.Navigation, related);
        if (!link.Navigation.Inverse.IsCollection)
        {
            object[] parentOnly = [parent.Entity];
            foreach (object item in related)
            {
                work.Relate(work.Entries[item], link.Navigation.Inverse, parentOnly);
            }
        }
    }

    private void Add(QueryPart part)
    {
        Parts.Add(part);

        // As in other mappers, a relationship is only loaded when the query returns the entity that has it.
        foreach ((EntityLink link, List<QueryStep> steps) in part.HasEntity ? part.Includes : [])
        {
            Add(new QueryPart(Parts.Count, part, link, steps));
        }
    }

    /// <summary>
    /// Writes the statement for all parts.
    /// </summary>
    /// <returns>The text.</returns>
    private partial string GetText();
}
