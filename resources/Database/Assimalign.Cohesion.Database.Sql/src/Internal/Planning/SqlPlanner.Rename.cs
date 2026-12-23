using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    // Use the same scopes, frozen outputs and overload positions as a normal
    // expansion. Only references resolved to this table version are edited.
    internal static string RenameQuery(SqlCatalog catalog, SqlFunctionEnvironment environment, SqlRenamePlan rename,
        string text, IReadOnlyList<string> calls, SqlCatalogFunction? function, CancellationToken token)
    {
        var query = SqlPersistedExpression.LoadQuery(text, rename.Table.Name);
        var pins = FunctionNodes(query).Select((call, index) => (call, key: calls[index])).ToDictionary(pair => pair.call, pair => pair.key);
        var planner = new SqlPlanner(catalog, null, environment.WithViewCalls(pins), token);
        var binding = new ViewBinding { Rename = rename, RenameText = text, RenamedSources = [] };
        if (function is null)
        {
            planner.ViewDefinitionBinding = binding;
            planner.PlanOnce(query);
        }
        else
        {
            var body = (SqlSubqueryExpression)SqlPersistedExpression.Load(function.Body, function.Name);
            var types = function.ParameterTypes.Select(name => SqlDefinitionBinder.ResolveType(name, environment)).ToArray();
            var parameters = function.ParameterNames.Select((name, i) => new SqlCatalogColumn(name, types[i].Storage,
                domainName: types[i].IsDomain ? types[i].Name : null) { Spatial = types[i].Spatial }).ToArray();
            planner.BindQueryBody(body, query, ParameterRelation(function.Name), parameters, binding,
                SqlFunctionResultSet.Load(function.ReturnType, environment) is not null);
        }
        if (rename.ColumnName is null)
        {
            RenameSources(query, text, binding, rename);
        }
        var result = new StringBuilder(text);
        foreach (var edit in binding.Edits.OrderByDescending(pair => pair.Key))
        { result.Remove(edit.Key, edit.Value.Length).Insert(edit.Key, edit.Value.Text); }
        var updated = SqlPersistedExpression.LoadQuery(result.ToString(), rename.Table.Name);
        string canonical = SqlExpressionRenderer.Render(updated);
        if (!SqlPersistedExpression.SameQuery(updated, SqlPersistedExpression.LoadQuery(canonical, rename.Table.Name)))
        { throw ViewError(ErrorMessages.ViewRoundTrip); }
        return canonical;
    }

    internal static void ValidateRenamedQueries(SqlCatalog catalog, SqlFunctionEnvironment environment,
        SqlCatalogTable replacement, SqlCatalogView[] views, SqlCatalogFunction[] functions, CancellationToken token)
    {
        if (views.Length == 0 && functions.Length == 0) { return; }
        var current = catalog.CaptureSnapshot();
        var updated = views.ToDictionary(view => SqlObjectIdentity.View(view.Schema, view.Name), StringComparer.OrdinalIgnoreCase);
        // Another table can take the new name while the rename prepares. Publication refuses that. In this
        // image the name means the renamed table, so the rename does not fail earlier on a wrong binding.
        var tables = current.Tables.Where(table => table.ObjectId == replacement.ObjectId ||
                !table.Schema.Equals(replacement.Schema, StringComparison.OrdinalIgnoreCase) ||
                !table.Name.Equals(replacement.Name, StringComparison.OrdinalIgnoreCase))
            .Select(table => table.ObjectId == replacement.ObjectId ? replacement : table);
        var snapshot = new SqlCatalogSnapshot(tables,
            [], current.DefaultCollation, current.Functions, current.Domains, current.Namespaces,
            current.Views.Select(view => updated.GetValueOrDefault(SqlObjectIdentity.View(view.Schema, view.Name), view)));
        var planner = new SqlPlanner(catalog, null, environment, token)
        { ViewImageState = new ViewImage(snapshot, new SqlBindingEntry<SqlFunctionEnvironment>(environment)) };
        foreach (var view in views) { planner.BindCatalogView(view); }
        foreach (var function in functions)
        {
            var types = function.ParameterTypes.Select(type => SqlDefinitionBinder.ResolveType(type, environment)).ToArray();
            var body = (SqlSubqueryExpression)SqlPersistedExpression.Load(function.Body, function.Name);
            BindFunctionQuery(catalog, environment, function, types, body, token, SqlFunctionResultSet.Load(function.ReturnType, environment), snapshot);
        }
    }

    // Frozen stars and merged output columns already name their resolved
    // operands. Preserve the join itself if only one input changes its name.
    private static void RewriteUsing(ViewBinding binding, SqlJoinClause join, List<string> comparisons)
    {
        var span = join.Location!;
        var lexer = new TokenLexer(binding.RenameText.AsSpan(span.Start, span.End - span.Start), SqlLanguageProfile.Instance.ToLexerOptions());
        int start = -1;
        while (lexer.MoveNext())
        {
            if (lexer.Current.Value.Equals("USING", StringComparison.OrdinalIgnoreCase))
            { start = span.Start + lexer.Current.Position; }
        }
        if (start < 0) { throw ViewError(ErrorMessages.ViewRoundTrip); }
        binding.Edits[start] = (span.End - start, "ON " + string.Join(" AND ", comparisons));
    }

    // Table references have no source spans. Give matching identifier tokens
    // distinct names in a second parse, then pair the FROM trees. This leaves
    // aliases, literals, CTEs and identically named objects in other schemas alone.
    private static void RenameSources(SqlQueryBodyExpression query, string text, ViewBinding binding, SqlRenamePlan rename)
    {
        string name = rename.Table.Name;
        string quoted = SqlObjectIdentity.Quote(name);
        var tagged = new StringBuilder(text);
        var positions = new Dictionary<string, (int Start, int Length)>(StringComparer.OrdinalIgnoreCase);
        var lexer = new TokenLexer(text, SqlLanguageProfile.Instance.ToLexerOptions());
        while (lexer.MoveNext())
        {
            var item = lexer.Current;
            if (!(item.Type == TokenType.QuotedIdentifier && item.Value.Equals(quoted, StringComparison.OrdinalIgnoreCase) ||
                item.Type == TokenType.Identifier && item.Value.Equals(name, StringComparison.OrdinalIgnoreCase))) { continue; }
            string tag = "__rename_" + item.Position.ToString(CultureInfo.InvariantCulture);
            int start = item.Position + tagged.Length - text.Length;
            tagged.Remove(start, item.Value.Length).Insert(start, SqlObjectIdentity.Quote(tag));
            positions.Add(tag, (item.Position, item.Value.Length));
        }
        var probe = SqlPersistedExpression.LoadQuery(tagged.ToString(), name);
        foreach (var (original, located) in NamedSources(query).Zip(NamedSources(probe)))
        {
            if (!binding.RenamedSources!.Contains(original)) { continue; }
            if (!positions.TryGetValue(located.TableName, out var span)) { throw ViewError(ErrorMessages.ViewRoundTrip); }
            string qualified = original.SchemaName is null ? SqlObjectIdentity.Quote(rename.Table.Schema) + "." : "";
            binding.Edits[span.Start] = (span.Length, qualified + SqlObjectIdentity.Quote(rename.NewName));
        }
    }

    private static IEnumerable<SqlTableReference> NamedSources(SqlQueryBodyExpression query)
    {
        foreach (var relation in Sources(query)) { yield return relation; }
        foreach (var node in SqlViewQuery.Nodes(query))
        {
            var inner = node switch
            {
                SqlSubqueryExpression scalar => scalar.Select,
                SqlExistsExpression exists => exists.Subquery,
                SqlInExpression member => member.Subquery,
                SqlQuantifiedComparisonExpression quantified => quantified.Subquery,
                _ => null,
            };
            if (inner is null) { continue; }
            foreach (var relation in Sources(inner)) { yield return relation; }
        }

        static IEnumerable<SqlTableReference> Sources(SqlQueryBodyExpression body)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            foreach (var cte in body.CommonTables)
            { foreach (var relation in Sources(cte.Body)) { yield return relation; } }
            if (body is SqlSetOperationExpression set)
            {
                foreach (var relation in Sources(set.Left)) { yield return relation; }
                foreach (var relation in Sources(set.Right)) { yield return relation; }
            }
            if (body is not SqlSelectExpression select) { yield break; }
            foreach (var source in SqlViewQuery.Relations(select.From))
            {
                if (source is SqlTableReference table) { yield return table; }
                if (source is SqlDerivedTableReference derived)
                { foreach (var relation in Sources(derived.Query)) { yield return relation; } }
            }
        }
    }
}
