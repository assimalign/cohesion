using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Collects what a query needs until its text is written. Each database adds how it finds the entities, and writes the text.
/// </summary>
internal sealed partial class QuerySelect
{
    public QuerySelect(QueryStatement statement)
    {
        Statement = statement;
    }

    public QueryStatement Statement { get; }

    /// <summary>
    /// Gets the values that each row returns.
    /// </summary>
    public List<string> Columns { get; } = [];

    public List<string> Conditions { get; } = [];

    public List<(string Text, bool IsDescending)> Order { get; } = [];

    public long Skip { get; set; }

    public long? Take { get; set; }

    public bool HasPage => Skip > 0 || Take is not null;

    public int AddColumn(string text)
    {
        int index = Columns.IndexOf(text);
        if (index < 0)
        {
            index = Columns.Count;
            Columns.Add(text);
        }

        return index;
    }

    /// <summary>
    /// Starts from a list of values and finds the rows by them, when a condition would read all of them instead.
    /// </summary>
    /// <param name="list">The text of a list with different values.</param>
    /// <param name="value">The value to find in it.</param>
    /// <returns><see langword="false"/> when the rows cannot be found that way, or already start from a list.</returns>
    public partial bool TryStartFrom(string list, string value);

    /// <summary>
    /// Remembers the sources and the conditions until now. A query for something that belongs to the rows repeats them to find
    /// these rows, and leaves out what is added later. Another call changes nothing.
    /// </summary>
    public partial void KeepRows();

    /// <summary>
    /// Finds a value in the groups of another query.
    /// </summary>
    /// <param name="groups">The other query. Its first columns are the ones to find a group by.</param>
    /// <param name="keys">The values of this query for these columns, or none when the other query runs for each row.</param>
    /// <param name="column">The column with the wanted value.</param>
    /// <returns>The text for the value. It is null without a group.</returns>
    public partial string AddGroups(QuerySelect groups, IReadOnlyList<string> keys, int column);
}
