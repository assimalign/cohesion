using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Places a second copy of a declaration beside the rehearsed objects. Keep table,
/// key and index names intact. Only a schema or a database-wide domain needs a new name.
/// </summary>
internal sealed class SqlDeclarationNames
{
    internal Dictionary<string, string> Schemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string> Domains { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal SqlCompiledSchema Copy(SqlCompiledSchema document, CancellationToken token = default)
    {
        // Fixed-length names also work for declarations at the identifier length limit.
        string prefix = "__check_" + Guid.NewGuid().ToString("N") + "_";
        var schemas = Map(document.Schemas.Append("dbo"), Schemas);
        var domains = Map(document.Types.Select(t => t.Name), Domains);
        var types = document.Types.Select(t => t with { Name = domains[t.Name] }).ToArray();
        var tables = new List<CompiledSchemaTable>();
        foreach (var table in document.Tables)
        {
            token.ThrowIfCancellationRequested();
            var columns = table.Columns.Select(c => c.CustomType is { } type && domains.TryGetValue(type, out var mapped)
                ? c with { CustomType = mapped } : c).ToArray();
            var constraints = table.Constraints.Select(c => c with
            {
                ReferencedSchema = c.ReferencedSchema is { } target ? schemas[target] : null,
                Expression = c.Expression is { } expression ? new(Rewrite(expression.CanonicalText, schemas)) : null,
            }).ToArray();
            var indexes = table.Indexes.Select(i => i.Predicate is { } predicate
                ? i with { Predicate = Rewrite(predicate, schemas) } : i).ToArray();
            tables.Add(new(table.Name, schemas[table.Schema], columns, table.PrimaryKey, indexes, constraints));
        }
        return new(document.Format, document.Name, document.AllowsDestructiveChanges, types, tables, Schemas.Keys.ToArray());

        Dictionary<string, string> Map(IEnumerable<string> names, Dictionary<string, string> reverse)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in names)
            {
                token.ThrowIfCancellationRequested();
                string mapped = prefix + map.Count;
                map.Add(name, mapped);
                reverse.Add(mapped, name);
            }
            return map;
        }
    }

    internal string OriginalExpression(string text) => Rewrite(text, Schemas);

    // Replace only the schema in schema.table.column, leaving literals, comments
    // and two-part column references alone.
    private static string Rewrite(string text, Dictionary<string, string> names)
    {
        if (!text.Contains('.')) { return text; }
        var tokens = new List<(TokenType Type, int Start, int Length)>();
        foreach (var token in new TokenLexer(text, SqlLanguageProfile.Instance.ToLexerOptions()))
        {
            if (token.Type != TokenType.Comment) { tokens.Add((token.Type, token.Position, token.Value.Length)); }
        }
        var result = new StringBuilder(text);
        for (int i = tokens.Count - 5; i >= 0; i--)
        {
            if (tokens[i + 1].Type != TokenType.Dot || tokens[i + 3].Type != TokenType.Dot) { continue; }
            var (kind, start, length) = tokens[i];
            string value = text.Substring(start, length);
            if (kind == TokenType.QuotedIdentifier) { value = value[1..^1]; }
            if (!names.TryGetValue(value, out var replacement)) { continue; }
            if (kind == TokenType.QuotedIdentifier) { replacement = "\"" + replacement + "\""; }
            result.Remove(start, length).Insert(start, replacement);
        }
        return result.ToString();
    }
}
