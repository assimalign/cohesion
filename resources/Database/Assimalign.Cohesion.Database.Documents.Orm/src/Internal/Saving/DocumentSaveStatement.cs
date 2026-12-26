using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Documents.Orm.Internal;

/// <summary>
/// Adds, changes or removes documents of one class.
/// </summary>
/// <param name="Map">The class.</param>
/// <param name="Text">The statement.</param>
/// <param name="Parameters">The values in the statement.</param>
/// <param name="ExpectedCount">How many documents it has to write.</param>
/// <param name="IsWhole">Whether the database writes all of the documents or none without a transaction.</param>
internal sealed record DocumentSaveStatement(EntityMap Map, string Text, QueryStatement Parameters, int ExpectedCount, bool IsWhole)
{
    /// <summary>
    /// Gets a query for the ids of the documents that are there with any version, or <see langword="null"/> when the statement
    /// does not compare a version.
    /// </summary>
    public string? FindText { get; private init; }

    /// <summary>
    /// Writes the statements for a save.
    /// </summary>
    /// <param name="plan">What changed.</param>
    /// <returns>The statements in their order. Each one takes a request.</returns>
    public static IReadOnlyList<DocumentSaveStatement> Create(SavePlan plan)
    {
        var pairs = plan.Pairs.ToLookup(pair => pair.Key.Source, pair => (pair.Key.Link, pair.Key.Target, pair.Value.IsAdded));
        EntityChange[] changes = [.. plan.Changes.Values.Where(change => change.IsChanged || pairs.Contains(change))];
        // A unique index holds after every document, so what only frees values goes first, and what only takes them last.
        return [.. DocumentRow.CreateReleases(changes)
            .Concat(changes.Select(change => DocumentRow.Create(change, pairs[change])).OfType<DocumentRow>())
            .DistinctBy(row => (row.Map, row.Action, Id: row.Values[0]))
            .OrderBy(row => row.Action switch { "DELETE" => 0, null => 3, _ => row.Values.Length == 1 ? 1 : 2 })
            .GroupBy(row => (row.Map, row.Action, row.Version), row => row.Values)
            .SelectMany(rows => Create(rows.Key.Map, rows.Key.Action, rows.Key.Version, rows))];
    }

    private static IEnumerable<DocumentSaveStatement> Create(EntityMap map, string? action, int? version, IEnumerable<object?[]> rows)
    {
        string collection = QueryStatement.Quote(map.Collection.Name);
        foreach (var (part, count) in DocumentWriter.ToElements(rows))
        {
            QueryStatement parameters = new();
            string source = parameters.AddParameter(part);
            if (action is null)
            {
                yield return new DocumentSaveStatement(map, $"INSERT INTO {collection} (KEY k, VALUE v) SELECT s[0] AS k, s[1] AS v FROM {source} AS s",
                    parameters, count, IsWhole: true);
                continue;
            }

            // Another class of the collection can have a document with the same key.
            string condition = map.Kind is { } kind ? $" WHERE t{kind.Slot.Access} = {parameters.AddParameter(kind.Slot.Mapping.ToSent(kind.Value))}" : "";
            string? find = null;
            if (version is { } index)
            {
                find = $"SELECT RAW META(t).id FROM {collection} AS t{condition}{(condition.Length > 0 ? " AND" : " WHERE")} META(t).id IN (SELECT RAW s[0] FROM {source} AS s)";
                condition += $"{(condition.Length > 0 ? " AND" : " WHERE")} t{map.Slots[map.Version!.Value].Access} = s[{index}]";
            }

            // The database changes the documents that it finds, also when others are missing.
            yield return new DocumentSaveStatement(map, $"MERGE INTO {collection} AS t USING {source} AS s ON META(t).id = s[0] WHEN MATCHED THEN {action}{condition}",
                parameters, count, IsWhole: count == 1) { FindText = find };
        }
    }
}
