using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <remarks>
/// This is for a database whose queries are a <c>SELECT</c>. The columns are named <c>c0</c>, <c>c1</c> and so on, and the
/// sources <c>t0</c>, <c>t1</c> and so on.
/// </remarks>
internal sealed partial class QuerySelect
{
    private string? _page;
    private (int Sources, int Conditions)? _rows;

    private QuerySelect(QuerySelect inner)
        : this(inner.Statement)
    {
        Inner = inner;
        // Its text comes last, because it receives a column for each of its values that is used.
        Sources.Add("");
    }

    /// <summary>
    /// Gets the <c>SELECT</c> that this one continues on, which is its first source.
    /// </summary>
    public QuerySelect? Inner { get; }

    /// <summary>
    /// Gets the sources with their joins.
    /// </summary>
    public List<string> Sources { get; } = [];

    public List<string> Groups { get; } = [];

    /// <summary>
    /// Gets the values that lead to the parent of a row when each parent has results of its own.
    /// </summary>
    public IReadOnlyList<string> Keys { get; set; } = [];

    /// <summary>
    /// Gets the position of a row when an inner <c>SELECT</c> has already numbered the rows of each parent.
    /// </summary>
    public string? Number { get; private set; }

    /// <summary>
    /// Adds a source.
    /// </summary>
    /// <param name="source">The quoted name, or the text of another source.</param>
    /// <param name="join">The kind of join when it is not the first source.</param>
    /// <param name="condition">Forms the condition of the join from the name of the new source.</param>
    /// <returns>The name of the new source.</returns>
    public string AddSource(string source, string join = "JOIN", Func<string, string>? condition = null)
    {
        if (Take is not null)
        {
            StartFromRows();
        }

        string name = $"t{Sources.Count}";
        Sources.Add(Sources.Count == 0 ? $"{source} AS {name}"
            : $"{join} {source} AS {name}{(condition is null ? "" : " ON " + condition(name))}");
        return name;
    }

    /// <summary>
    /// Continues with a <c>SELECT</c> on the results of this one.
    /// </summary>
    /// <returns>The new <c>SELECT</c> with the same order.</returns>
    public QuerySelect Nest()
    {
        QuerySelect outer = new(this);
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
        text.Append(result).Append(" FROM ").AppendJoin(' ', Enumerable.Range(0, Sources.Count).Select(GetSource));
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
    /// Finds the rows before the sources that come next, so that the database reads these only for the rows. It changes nothing
    /// when a row is more than the one of the first source, or when another <c>SELECT</c> has found the rows already.
    /// </summary>
    private void StartFromRows()
    {
        if (Inner is null && Groups.Count == 0 && !(Keys.Count > 0 && HasPage)
            && Sources.Skip(1).All(source => source.StartsWith("LEFT JOIN", StringComparison.Ordinal)) && TryStartFromRows())
        {
            Conditions.Clear();
            (Skip, Take, _page, _rows) = (0, null, null, (1, 0));
        }
    }

    public partial void KeepRows() => _rows ??= (Sources.Count, Conditions.Count);

    /// <summary>
    /// Writes what finds the rows, for a query that reads only what belongs to them.
    /// </summary>
    /// <param name="isFirst">Whether that query needs only values of the first source.</param>
    /// <returns>
    /// The text that comes after <c>FROM</c>, or <see langword="null"/> for the rows of a whole table. Then it is faster to read
    /// everything.
    /// </returns>
    private string? GetRows(bool isFirst)
    {
        string first = GetFirstSource();
        (int sources, int conditions) = _rows ?? (1, 0);
        if (first.StartsWith('"') && conditions == 0)
        {
            return null;
        }

        IEnumerable<string> others = Sources.Take(isFirst ? sources : Sources.Count).Skip(1).Where(source => source != "LEFT JOIN");
        return string.Join(' ', others.Prepend(first)) + (conditions == 0 ? "" : $" WHERE {string.Join(" AND ", Conditions.Take(conditions))}");
    }

    /// <summary>
    /// Makes the rows the first source, with all conditions and the page.
    /// </summary>
    /// <returns><see langword="false"/> when that would cost more than it saves.</returns>
    private partial bool TryStartFromRows();

    /// <summary>
    /// Writes the first source without anything that belongs to its rows.
    /// </summary>
    /// <returns>The text, which starts with the quoted name when it is a whole table.</returns>
    private partial string GetFirstSource();

    /// <summary>
    /// Writes a source with its name and its join.
    /// </summary>
    /// <param name="index">Its index in <see cref="Sources"/>.</param>
    /// <returns>The text.</returns>
    private partial string GetSource(int index);
}
