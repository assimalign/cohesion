using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Graph.Client;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <remarks>
/// A related entity is in the row of its parent. A collection is found once for each parent, by a nested query that returns
/// the row of the parent as well: <c>CALL (n0) { RETURN 0 AS p, [...] AS r UNION ALL MATCH (n0)... RETURN 1 AS p, [...] AS r }</c>.
/// Each row then has the number of its part, and its values as a list.
/// </remarks>
internal sealed partial class QueryPlan
{
    /// <summary>
    /// Gets whether there are rows for several parts.
    /// </summary>
    private bool HasNumbers => Parts.Exists(part => part.Select != Parts[0].Select);

    public List<T> Read<T>(GraphResultSet rows, UnitOfWork work)
    {
        if (!HasNumbers)
        {
            return Read<T>(_ => rows.Select(row => new QueryRow(row)), work);
        }

        ILookup<long, QueryRow> parts = rows.ToLookup(row => (long)row[0]!, row => new QueryRow((object?[])row[1]!));
        return Read<T>(part => parts[GetFirst(part).Index], work);
    }

    private partial string GetText()
    {
        foreach (QueryPart part in Parts.Where(part => part.Link is { IsCollection: true }))
        {
            part.Parent!.Select.ClosePage();
        }

        if (!HasNumbers)
        {
            return Parts[0].Select.ToText(Parts[0].Select.Columns.Count == 0 ? "0" : string.Join(", ", Parts[0].Select.Columns));
        }

        QueryPart[] repeated = [.. Parts.Where(part => IsRepeated(part) && GetCollections(part).Any())];
        foreach (QueryPart part in repeated)
        {
            for (QueryPart? other = part; other is not null; other = other.Parent)
            {
                QueryPart first = GetFirst(other);
                first.Select.Key = [.. first.Source.Key.Select(value => value.Text)];
            }
        }

        return string.Join(" UNION ALL ", repeated.Select(part => $"{Find(part)} {part.Select.Call(Write(GetCollections(part)))} RETURN p, r")
            .Prepend(Write(Parts[0])));
    }

    /// <summary>
    /// Gets the part that has the rows for another one: itself, or the parent of one related entity.
    /// </summary>
    /// <param name="part">The other part.</param>
    /// <returns>The part.</returns>
    private QueryPart GetFirst(QueryPart part) => Parts.First(other => other.Select == part.Select);

    private IEnumerable<QueryPart> GetCollections(QueryPart part) => Parts.Where(other => other.Parent == part && other.Link!.IsCollection);

    // Several entities can lead to the same one, such as orders to their customer.
    private static bool IsRepeated(QueryPart part)
        => part.Link is { } link && (link.Inverse.IsCollection || !link.IsCollection && IsRepeated(part.Parent!));

    private string Write(IEnumerable<QueryPart> parts) => string.Join(" UNION ALL ", parts.Select(Write));

    private string Write(QueryPart part)
    {
        string result = $"{part.Index} AS p, [{string.Join(", ", part.Select.Columns)}] AS r";
        QueryPart[] nested = [.. Parts.Where(other => other.Select == part.Select && !IsRepeated(other)).SelectMany(GetCollections)];
        return nested.Length == 0 ? part.Select.ToText(result) : $"{part.Select.ToNestedText($"RETURN {result} UNION ALL {Write(nested)}")} RETURN p, r";
    }

    // Finds the entities of a part again, and each of them once.
    private string Find(QueryPart part)
    {
        string name = part.Source.Name;
        if (GetFirst(part).Parent is not { } parent)
        {
            return IsRepeated(part) ? $"{part.Select.ToText()} WITH DISTINCT {name}" : part.Select.ToText();
        }

        // An item can lead back to its parent, which has its name already.
        string result = name == parent.Source.Name ? $"TRUE AS {part.Select.Statement.AddName('a')} LIMIT 1" : name;
        string text = $"{Find(parent)} {parent.Select.Call($"{part.Select.ToText()} RETURN {result}")}";
        return IsRepeated(part) ? $"{text} WITH DISTINCT {name}" : text;
    }
}
