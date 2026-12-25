using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Collects the parts of one <c>SELECT</c> until its text is needed. Each database adds what its joins can do.
/// </summary>
internal sealed partial class QuerySelect
{
    private string? _page;

    public QuerySelect(QueryStatement statement, QuerySelect? inner = null)
    {
        Statement = statement;
        Inner = inner;
        if (inner is not null)
        {
            // Its text comes last, because it receives a column for each of its values that is used.
            Sources.Add("");
        }
    }

    public QueryStatement Statement { get; }

    /// <summary>
    /// Gets the <c>SELECT</c> that this one continues on, which is its first source.
    /// </summary>
    public QuerySelect? Inner { get; }

    /// <summary>
    /// Gets the columns, which are named <c>c0</c>, <c>c1</c> and so on.
    /// </summary>
    public List<string> Columns { get; } = [];

    /// <summary>
    /// Gets the sources with their joins, which are named <c>t0</c>, <c>t1</c> and so on.
    /// </summary>
    public List<string> Sources { get; } = [];

    public List<string> Conditions { get; } = [];

    public List<string> Groups { get; } = [];

    public List<(string Text, bool IsDescending)> Order { get; } = [];

    /// <summary>
    /// Gets the values that lead to the parent of a row when each parent has results of its own.
    /// </summary>
    public IReadOnlyList<string> Keys { get; set; } = [];

    /// <summary>
    /// Gets the position of a row when an inner <c>SELECT</c> has already numbered the rows of each parent.
    /// </summary>
    public string? Number { get; private set; }

    public long Skip { get; set; }

    public long? Take { get; set; }

    public bool HasPage => Skip > 0 || Take is not null;

    /// <summary>
    /// Adds a source.
    /// </summary>
    /// <param name="source">The quoted name, or the text of another source.</param>
    /// <param name="join">The kind of join when it is not the first source.</param>
    /// <param name="condition">Forms the condition of the join from the name of the new source.</param>
    /// <returns>The name of the new source.</returns>
    public string AddSource(string source, string join = "JOIN", Func<string, string>? condition = null)
    {
        string name = $"t{Sources.Count}";
        Sources.Add(Sources.Count == 0 ? $"{source} AS {name}"
            : $"{join} {source} AS {name}{(condition is null ? "" : " ON " + condition(name))}");
        return name;
    }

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
    /// Finds a value in the groups of another <c>SELECT</c>.
    /// </summary>
    /// <param name="groups">The other <c>SELECT</c>. Its first columns are the ones to find a group by.</param>
    /// <param name="keys">The values of this <c>SELECT</c> for these columns.</param>
    /// <param name="column">The column with the wanted value.</param>
    /// <returns>The text for the value. It is null without a group.</returns>
    public partial string AddGroups(QuerySelect groups, IReadOnlyList<string> keys, int column);

    /// <summary>
    /// Continues with a <c>SELECT</c> on the results of this one.
    /// </summary>
    /// <returns>The new <c>SELECT</c> with the same order.</returns>
    public QuerySelect Nest()
    {
        QuerySelect outer = new(Statement, this);
        if (Keys.Count > 0 && HasPage)
        {
            string number = outer.Import(GetNumber());
            if (Skip > 0)
            {
                outer.Conditions.Add($"{number} > {Statement.AddParameter(Skip)}");
            }

            if (Take is { } take)
            {
                outer.Conditions.Add($"{number} <= {Statement.AddParameter(Skip + take)}");
            }

            outer.Order.Add((number, false));
            outer.Number = number;
            (Skip, Take) = (0, null);
            Order.Clear();
        }
        else
        {
            outer.Order.AddRange(Order.Select(part => (outer.Import(part.Text), part.IsDescending)));
        }

        outer.Keys = [.. Keys.Select(outer.Import)];
        return outer;
    }

    /// <summary>
    /// Makes a value of the inner <c>SELECT</c> available in this one.
    /// </summary>
    /// <param name="text">The value in the inner <c>SELECT</c>.</param>
    /// <returns>The value in this one.</returns>
    public string Import(string text) => $"t0.c{Inner!.AddColumn(text)}";

    /// <summary>
    /// Forms the position of a row, which starts again for each parent.
    /// </summary>
    /// <returns>The position, or zero when the rows have no order.</returns>
    public string GetNumber()
    {
        // A page counts its own rows, because the ones before it may have left out some.
        if (!HasPage && Number is not null && Order is [(var first, false)] && first == Number)
        {
            return Number;
        }

        if (Order.Count == 0 && !HasPage)
        {
            return "0";
        }

        string[] parts = [Keys.Count > 0 ? $"PARTITION BY {string.Join(", ", Keys)}" : "", GetOrder()];
        return $"ROW_NUMBER() OVER ({string.Join(' ', parts.Where(part => part.Length > 0))})";
    }

    /// <summary>
    /// Writes the statement with its columns.
    /// </summary>
    /// <param name="isNamed">Whether the columns get their names, which only a statement around this one needs.</param>
    /// <returns>The text.</returns>
    public string ToText(bool isNamed = true) => ToText(Columns.Count == 0 ? "1"
        : string.Join(", ", Columns.Select((column, index) => isNamed ? $"{column} AS c{index}" : column)));

    /// <summary>
    /// Writes the statement.
    /// </summary>
    /// <param name="result">The text for what each row returns.</param>
    /// <param name="isOrdered">Whether the order of the rows matters. For a page it always does.</param>
    /// <returns>The text.</returns>
    public string ToText(string result, bool isOrdered = true)
    {
        StringBuilder text = new("SELECT ");
        text.Append(result).Append(" FROM ").AppendJoin(' ', Sources.Skip(1).Prepend(GetFirstSource()));
        if (Conditions.Count > 0)
        {
            text.Append(" WHERE ").AppendJoin(" AND ", Conditions);
        }

        if (Groups.Count > 0)
        {
            text.Append(" GROUP BY ").AppendJoin(", ", Groups);
        }

        if (Order.Count > 0 && (isOrdered || HasPage))
        {
            text.Append(' ').Append(GetOrder());
        }

        // The statement can have this text several times, and the parameters only once.
        _page ??= (Take is { } take ? $" LIMIT {Statement.AddParameter(take)}" : "") + (Skip > 0 ? $" OFFSET {Statement.AddParameter(Skip)}" : "");
        return text.Append(_page).ToString();
    }

    private string GetOrder()
        => Order.Count == 0 ? "" : $"ORDER BY {string.Join(", ", Order.Select(part => part.IsDescending ? $"{part.Text} DESC" : part.Text))}";

    /// <summary>
    /// Writes the first source with its name.
    /// </summary>
    /// <returns>The text.</returns>
    private partial string GetFirstSource();
}
