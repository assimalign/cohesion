using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Collects the parts of one <c>SELECT</c> until its text is needed.
/// </summary>
internal sealed class SqlSelect
{
    public SqlSelect(SqlStatement statement, SqlSelect? inner = null)
    {
        Statement = statement;
        Inner = inner;
        if (inner is not null)
        {
            // Its text comes last, because it receives a column for each of its values that is used.
            Sources.Add("");
        }
    }

    public SqlStatement Statement { get; }

    /// <summary>
    /// Gets the <c>SELECT</c> that this one continues on, which is its first source.
    /// </summary>
    public SqlSelect? Inner { get; }

    /// <summary>
    /// Gets the columns, which are named <c>c0</c>, <c>c1</c> and so on.
    /// </summary>
    public List<string> Columns { get; } = [];

    /// <summary>
    /// Gets the tables with their joins, which are named <c>t0</c>, <c>t1</c> and so on.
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
    /// Adds a table or a derived table.
    /// </summary>
    /// <param name="source">The quoted name or the text in parentheses.</param>
    /// <param name="join">The kind of join when it is not the first source.</param>
    /// <param name="condition">Forms the condition of the join from the name of the new source.</param>
    /// <returns>The name of the new source.</returns>
    public string AddSource(string source, string join = "JOIN", Func<string, string>? condition = null)
    {
        string name = $"t{Sources.Count}";
        Sources.Add(Sources.Count == 0 ? $"{source} AS {name}" : $"{join} {source} AS {name} ON {condition!(name)}");
        return name;
    }

    /// <summary>
    /// Adds a derived table on the optional side of a join, unless the same one is there already.
    /// </summary>
    /// <param name="inner">The derived table. Its first columns are the ones to join by.</param>
    /// <param name="keys">The values of this <c>SELECT</c> for these columns.</param>
    /// <returns>The name of the source.</returns>
    public string AddDerived(SqlSelect inner, IReadOnlyList<string> keys)
    {
        string text = $"({inner.ToText()})";
        int index = Sources.FindIndex(source => source.StartsWith($"LEFT JOIN {text} AS ", StringComparison.Ordinal));
        return index >= 0 ? $"t{index}" : AddSource(text, "LEFT JOIN",
            name => string.Join(" AND ", keys.Select((key, i) => $"{name}.c{i} = {key}")));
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
    /// Starts from a list of values and finds the rows by them, because only a join can use an index for several values.
    /// </summary>
    /// <param name="list">The parameter with different values.</param>
    /// <param name="column">The column to find them in.</param>
    /// <returns><see langword="false"/> when the rows do not come from a table, or already start from a list.</returns>
    public bool TryStartFrom(string list, string column)
    {
        if (Inner is not null || Keys.Count > 0 || !column.StartsWith("t0.", StringComparison.Ordinal) || !Sources[0].StartsWith('"'))
        {
            return false;
        }

        Sources[0] = $"unnest({list}) AS i (k) JOIN {Sources[0]} ON {column} = i.k";
        return true;
    }

    /// <summary>
    /// Continues with a <c>SELECT</c> on the results of this one.
    /// </summary>
    /// <returns>The new <c>SELECT</c> with the same order.</returns>
    public SqlSelect Nest()
    {
        SqlSelect outer = new(Statement, this);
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
        if (Number is not null && Order is [(var first, false)] && first == Number)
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

    public string ToText(bool isNamed = true)
    {
        StringBuilder text = new("SELECT ");
        text.AppendJoin(", ", Columns.Count == 0 ? ["1"] : Columns.Select((column, index) => isNamed ? $"{column} AS c{index}" : column));
        text.Append(" FROM ").AppendJoin(' ', Inner is null ? Sources : Sources.Skip(1).Prepend($"({Inner.ToText()}) AS t0"));
        if (Conditions.Count > 0)
        {
            text.Append(" WHERE ").AppendJoin(" AND ", Conditions);
        }

        if (Groups.Count > 0)
        {
            text.Append(" GROUP BY ").AppendJoin(", ", Groups);
        }

        if (Order.Count > 0)
        {
            text.Append(' ').Append(GetOrder());
        }

        if (Take is { } take)
        {
            text.Append(" LIMIT ").Append(Statement.AddParameter(take));
        }

        if (Skip > 0)
        {
            text.Append(" OFFSET ").Append(Statement.AddParameter(Skip));
        }

        return text.ToString();
    }

    private string GetOrder()
        => Order.Count == 0 ? "" : $"ORDER BY {string.Join(", ", Order.Select(part => part.IsDescending ? $"{part.Text} DESC" : part.Text))}";
}
