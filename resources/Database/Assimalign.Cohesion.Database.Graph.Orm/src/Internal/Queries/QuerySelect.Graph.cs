using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

using Assimalign.Cohesion.Database.Graph.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <remarks>
/// A query is a list of clauses. Each adds something to the rows of those before it: a related entity, a result of a nested
/// query, or a page.
/// </remarks>
internal sealed partial class QuerySelect
{
    private readonly List<GraphClause> _clauses = [];
    private readonly Dictionary<string, string> _results = [];
    private IReadOnlyList<(string Text, bool IsDescending)> _sorted = [];
    private GraphPath? _start;
    private (EntitySource Node, string Keys)? _list;
    private bool _hasKey;

    /// <summary>
    /// Gets or sets the query around this one, whose names this one can use.
    /// </summary>
    public QuerySelect? Outer { get; set; }

    /// <summary>
    /// Gets or sets the values that identify a row. A page needs them when the statement has to find the same rows twice.
    /// </summary>
    public IReadOnlyList<string> Key { get; set; } = [];

    [GeneratedRegex(@"^([ne]\d+)\.""(?:[^""]|"""")*""$")]
    private static partial Regex Property { get; }

    /// <summary>
    /// Gets the pattern for the words that can make something else of a null, in the first group. The other matches are quoted.
    /// </summary>
    [GeneratedRegex(@"""(?:[^""]|"""")*""|'(?:[^']|'')*'|\b(IS|AND|OR|CASE|COALESCE)\b")]
    private static partial Regex NullTests { get; }

    /// <summary>
    /// Starts with a pattern.
    /// </summary>
    /// <param name="path">The pattern.</param>
    public void Start(GraphPath path)
    {
        _start = path;
        _clauses.Add(new GraphClause(path.ToString, QueryStatement.GetNames(path.Text)) { IsMatch = true });
    }

    /// <summary>
    /// Adds a clause. When the query already has a page, the clause is only for the rows of the page.
    /// </summary>
    /// <param name="clause">The clause.</param>
    public void Add(GraphClause clause)
    {
        ClosePage();
        _clauses.Add(clause);
        _sorted = [];
    }

    public partial bool TryStartFrom(string list, string value)
    {
        if (_start is null || Property.Match(value) is not { Success: true } property || !TryStartAt(property.Groups[1].Value)
            || _start.Nodes.Find(node => node.Key is [{ Text: var key }] && key == value) is not { } node)
        {
            return false;
        }

        if (GetKeys(list) is null)
        {
            _hasKey = true;
            return false;
        }

        if (_list is not null)
        {
            return false;
        }

        _list = (node, list);
        return true;
    }

    // A nested query runs for one row, so it never looks for the others.
    public partial void KeepRows()
    {
    }

    public partial string AddGroups(QuerySelect groups, IReadOnlyList<string> keys, int column)
    {
        bool isSearch = groups.Columns.Count == 0;
        string text = groups.ToText(isSearch ? "TRUE" : groups.Columns[column]);
        List<string> inner = [.. QueryStatement.GetNames(text).Except(GetNames())];

        // The same nested query has other names each time.
        string pattern = QueryStatement.Names.Replace(text, match => inner.IndexOf(match.Value) is >= 0 and var index ? $"#{index}" : match.Value);
        if (!_results.TryGetValue(pattern, out string? result))
        {
            result = Statement.AddName('a');
            Add(new GraphClause(isSearch ? $"OPTIONAL {Call($"{text} AS {result} LIMIT 1")}" : Call($"{text} AS {result}"), result));
            _results.Add(pattern, result);
        }

        return result;
    }

    /// <summary>
    /// Continues with the rows of the page.
    /// </summary>
    public void ClosePage()
    {
        if (!HasPage)
        {
            return;
        }

        PlaceConditions();
        string[] names = [.. _clauses.SelectMany(clause => clause.Names).Distinct()];
        (string, bool)[] order = [.. Order];
        string page = GetPage();
        _clauses.Add(new GraphClause(() => $"WITH {string.Join(", ", names)}{GetOrder([.. order, .. Key.Select(key => (key, false))])}{page}", names));
        _sorted = order;
        (Skip, Take) = (0, null);
    }

    /// <summary>
    /// Writes the clauses that find the rows.
    /// </summary>
    /// <returns>The text without a result.</returns>
    public string ToText()
    {
        PlaceConditions();
        return string.Join(' ', _clauses);
    }

    /// <summary>
    /// Writes the query.
    /// </summary>
    /// <param name="result">The text for what each row returns.</param>
    /// <returns>The text.</returns>
    public string ToText(string result) => $"{ToText()} RETURN {result}{GetOrder(Order)}{GetPage()}";

    /// <summary>
    /// Writes the query with a nested one for each row, in the order of the rows. A page has to be closed before.
    /// </summary>
    /// <param name="nested">The text of the nested query.</param>
    /// <returns>The text without a result.</returns>
    public string ToNestedText(string nested)
    {
        string order = Order.SequenceEqual(_sorted) ? "" : $" WITH {string.Join(", ", _clauses.SelectMany(clause => clause.Names).Distinct())}{GetOrder(Order)}";
        return $"{ToText()}{order} {Call(nested)}";
    }

    /// <summary>
    /// Writes a nested query that runs for each row.
    /// </summary>
    /// <param name="text">The text of the nested query.</param>
    /// <returns>The clause.</returns>
    public string Call(string text) => $"CALL ({string.Join(", ", QueryStatement.GetNames(text).Intersect(GetNames()))}) {{ {text} }}";

    private IEnumerable<string> GetNames() => _clauses.SelectMany(clause => clause.Names).Concat(Outer?.GetNames() ?? []);

    private object[]? GetKeys(string list) => Statement.Parameters[GetIndex(list)] as object[];

    private static int GetIndex(string parameter) => int.Parse(parameter.AsSpan(2), CultureInfo.InvariantCulture);

    /// <summary>
    /// Makes a related entity a part of the first pattern. That loses nothing, because the condition on it drops the rows that
    /// have none.
    /// </summary>
    /// <param name="name">The name of the entity.</param>
    /// <returns>Whether the pattern has the entity now.</returns>
    private bool TryStartAt(string name)
    {
        if (_clauses[0].Names.Contains(name))
        {
            return true;
        }

        if (_clauses.Find(clause => clause.Reference?.End.Name == name) is not { Reference: { } hop } clause || !TryStartAt(hop.Start.Name) || !_start!.TryAdd(hop))
        {
            return false;
        }

        _clauses.Remove(clause);
        _clauses[0].Names.Add(name);
        return true;
    }

    // Each condition goes to the first clause that has all it needs, so that the next ones run for fewer rows.
    private void PlaceConditions()
    {
        if (_start is not null)
        {
            // Without one of these words, a condition is null for a row without the related entity, and drops it.
            foreach (string name in Conditions.Where(condition => !NullTests.Matches(condition).Any(match => match.Groups[1].Success))
                .SelectMany(QueryStatement.GetNames))
            {
                TryStartAt(name);
            }
        }

        if (_list is { } list)
        {
            StartFrom(list.Node, list.Keys);
        }

        (_start, _list) = (null, null);
        foreach (string condition in Conditions)
        {
            string[] names = [.. QueryStatement.GetNames(condition)];
            (_clauses.FindLast(clause => clause.Names.Intersect(names).Any()) ?? _clauses[0]).Conditions.Add(condition);
        }

        Conditions.Clear();
    }

    // The database uses an index for one key, and never for a list of them.
    private void StartFrom(EntitySource node, string list)
    {
        string value = node.Key[0].Text;
        if (_hasKey)
        {
            Conditions.Add($"{value} IN {list}");
            return;
        }

        object[] keys = GetKeys(list)!;
        Statement.Parameters[GetIndex(list)] = keys[0];
        string[] parameters = [list, .. keys.Skip(1).Select(Statement.AddParameter)];
        if (_start!.Nodes.Count == 1)
        {
            _clauses.RemoveAt(0);
        }

        string searches = string.Join(" UNION ALL ", parameters.Select(key => $"MATCH {node.Pattern} WHERE {value} = {key} RETURN {node.Name}"));
        _clauses.Insert(0, new GraphClause($"CALL () {{ {searches} }}", node.Name));
    }

    // As in C#, null comes before every value.
    private static string GetOrder(IReadOnlyCollection<(string Text, bool IsDescending)> order) => order.Count == 0 ? ""
        : $" ORDER BY {string.Join(", ", order.Select(part => $"{part.Text} {(part.IsDescending ? "DESC NULLS LAST" : "NULLS FIRST")}"))}";

    private string GetPage()
        => (Skip > 0 ? $" SKIP {Statement.AddParameter(Skip)}" : "") + (Take is { } take ? $" LIMIT {Statement.AddParameter(take)}" : "");
}
