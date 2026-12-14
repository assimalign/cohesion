using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed class SqlContext
{
    internal static bool EndsFrom(string symbol) => symbol is "SELECT" or "WHERE" or "GROUP" or "ORDER"
        or "HAVING" or "SET" or "RETURNING" or "VALUES" or "LIMIT" or "OFFSET" or "UNION" or "INTERSECT"
        or "EXCEPT" or "WINDOW";

    private sealed record Source(SqlObjectName Name, string? Alias, int Index);

    internal string? Schema { get; }
    internal bool ExpectsRelation { get; }
    internal bool Qualified { get; }
    internal SqlObjectName? Relation { get; }
    internal bool IsTableName { get; }

    internal SqlContext(StatementTokens words, int index)
    {
        bool dot = words[index - 1].Type == TokenType.Dot;
        Qualified = dot && words[index - 2].IsName;
        int previous = index - (Qualified ? 3 : 1);
        ExpectsRelation = words[previous].Symbol is "FROM" or "JOIN" or "INTO" or "UPDATE";

        // Inspect the whole statement, including FROM/JOIN aliases following the select list.
        var sources = new List<Source>();
        int depth = 0;
        bool inFrom = false;
        bool expression = false;
        for (int i = 0; i < words.Count; i++)
        {
            string symbol = words[i].Symbol;
            if (symbol == "(")
            {
                depth++;
                continue;
            }
            if (symbol == ")")
            {
                depth--;
                continue;
            }
            if (depth != 0)
            {
                continue;
            }
            if (symbol is "FROM" or "JOIN")
            {
                inFrom = true;
            }
            else if (EndsFrom(symbol))
            {
                inFrom = false;
            }
            bool fromComma = inFrom && symbol == ",";
            if (fromComma && i == previous)
            {
                ExpectsRelation = true;
            }
            bool source = symbol is "FROM" or "JOIN" or "UPDATE" or "INTO" || fromComma;
            if (source)
            {
                int name = i + 1;
                string schema = "dbo";
                if (words[name].IsName && words[name + 1].Type == TokenType.Dot)
                {
                    schema = words[name].SqlName;
                    name += 2;
                }
                if (words[name].IsName)
                {
                    int alias = words[name + 1].Symbol == "AS" ? name + 2 : name + 1;
                    sources.Add(new Source(new SqlObjectName(schema, words[name].SqlName),
                        words[alias].IsName ? words[alias].SqlName : null, name));
                }
            }
            if (i < index)
            {
                if (source || symbol is "LIMIT" or "OFFSET" or "VALUES")
                {
                    expression = false;
                }
                else if (symbol is "SELECT" or "WHERE" or "BY" or "HAVING" or "ON" or "SET" or "RETURNING")
                {
                    expression = true;
                }
            }
        }

        if (ExpectsRelation && Qualified)
        {
            Schema = words[index - 2].SqlName;
        }
        Source? FindSource(string qualifier) =>
            sources.Find(source => StringComparer.OrdinalIgnoreCase.Equals(source.Alias, qualifier))
            ?? sources.Find(source => StringComparer.OrdinalIgnoreCase.Equals(source.Name.Name, qualifier));

        if (sources.Find(source => source.Index == index) is { } table)
        {
            Relation = table.Name;
            IsTableName = true;
        }
        else if (words[index + 1].Type == TokenType.Dot && FindSource(words[index].SqlName) is { } qualifierSource)
        {
            Relation = qualifierSource.Name;
            IsTableName = true;
        }
        else if (Qualified && !ExpectsRelation)
        {
            string qualifier = words[index - 2].SqlName;
            Relation = FindSource(qualifier)?.Name
                ?? new SqlObjectName(words[index - 3].Symbol == "." ? words[index - 4].SqlName : "dbo", qualifier);
        }
        else if (expression && sources.Count == 1 && !dot && !ExpectsRelation)
        {
            Relation = sources[0].Name;
        }
    }
}
