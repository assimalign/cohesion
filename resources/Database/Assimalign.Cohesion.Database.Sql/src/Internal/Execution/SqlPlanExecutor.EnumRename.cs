using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Stored expressions contain canonical SQL, even when a plan has folded a
    // literal to a label ID. Never replace text blindly: the same literal can
    // also be ordinary text or a label of an independent type.
    private void CheckEnumRename(SqlEnumDefinition type, string oldLabel, CancellationToken cancellationToken)
    {
        string literal = "'" + oldLabel.Replace("'", "''") + "'";
        var related = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SqlDefinitionBinder.DomainKey(type.Name) };
        var tables = _catalog.Tables;
        var domains = _catalog.Domains;
        var functions = _catalog.Functions;
        var views = _catalog.Views;
        foreach (var table in tables)
        {
            foreach (var column in table.Columns)
            {
                if (column.Enum != type) { continue; }
                related.Add(SqlObjectIdentity.Column(table.ObjectId, column.Name));
                related.Add(SqlObjectIdentity.FunctionColumn(table.Schema, table.Name, column.Name));
            }
        }

        // A literal may take its type implicitly through a domain, a pinned
        // overload or a view column. Follow those identities to a fixed point.
        bool added;
        do
        {
            added = false;
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var domain in domains)
            {
                if (SqlDefinitionBinder.DefinitionDependencies(domain).Any(related.Contains))
                { added |= related.Add(SqlDefinitionBinder.DomainKey(domain.Name)); }
            }
            foreach (var function in functions)
            {
                if (function.Dependencies.Any(related.Contains) || function.BodyFunctionCalls.Any(related.Contains))
                { added |= related.Add("F:" + function.Signature); }
            }
            foreach (var view in views)
            {
                if (view.Dependencies.Any(related.Contains) || view.FunctionCalls.Any(related.Contains))
                { added |= related.Add(SqlObjectIdentity.View(view.Schema, view.Name)); }
            }
        } while (added);

        foreach (var domain in domains)
        {
            if (related.Contains(SqlDefinitionBinder.DomainKey(domain.Name)) &&
                (ContainsLabel(domain.DefaultLiteral) || ContainsLabel(domain.CheckExpression)))
            { Refuse($"domain '{domain.Name}'"); }
        }
        foreach (var function in functions)
        {
            if (related.Contains("F:" + function.Signature) && ContainsLabel(function.Body))
            { Refuse($"function '{function.Signature}'"); }
        }
        foreach (var view in views)
        {
            if (related.Contains(SqlObjectIdentity.View(view.Schema, view.Name)) && ContainsLabel(view.Definition))
            { Refuse($"view '{view.Schema}.{view.Name}'"); }
        }
        foreach (var table in tables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var column in table.Columns)
            {
                string name = $"'{table.Schema}.{table.Name}.{column.Name}'";
                Check(column.DefaultLiteral, column.DefaultFunctionCalls, $"DEFAULT of {name}", column.Enum);
                Check(column.MissingValueLiteral, [], $"missing value of {name}", column.Enum);
                if (column.Generation is { } generated)
                { Check(generated.Text, generated.Calls, $"generated column {name}", column.Enum, materialized: true); }
            }
            foreach (var check in table.Constraints)
            {
                Check(check.CheckExpression, check.CheckFunctionCalls, $"CHECK '{check.Name}' on '{table.Schema}.{table.Name}'");
            }
            foreach (var index in _catalog.GetIndexes(table.ObjectId))
            {
                Check(index.Predicate, index.PredicateFunctionCalls, $"index '{index.Name}' on '{table.Schema}.{table.Name}'", materialized: true);
            }

            void Check(string? text, IReadOnlyList<string> calls, string subject, SqlEnumDefinition? target = null,
                bool materialized = false)
            {
                if (text is null) { return; }
                bool literalMatch = ContainsLabel(text);
                if (!literalMatch && !materialized) { return; }
                if (literalMatch && target == type || calls.Any(related.Contains)) { Refuse(subject); }
                var expression = SqlPersistedExpression.Load(text, subject);
                if (ReferencesType(expression) && (literalMatch || ReadsSpelling(expression))) { Refuse(subject); }
            }

            // A text conversion may change stored output or index membership
            // even when the predicate contains no literal equal to the label.
            bool ReadsSpelling(SqlExpression expression)
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                if (expression is SqlFunctionCallExpression or SqlLikeExpression or SqlBinaryExpression { Operator: SqlBinaryOperator.DoublePipe } ||
                    expression is SqlCastExpression cast && SqlTypeRules.TrySplit(cast.TargetType, out string name, out _, out _) &&
                    !related.Contains(SqlDefinitionBinder.DomainKey(name))) { return true; }
                foreach (var child in SqlPlanner.Children(expression))
                {
                    if (ReadsSpelling(child)) { return true; }
                }
                return false;
            }

            bool ReferencesType(SqlExpression expression)
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                if (expression is SqlColumnReferenceExpression reference && table.FindColumn(reference.ColumnName)?.Enum == type ||
                    expression is SqlCastExpression cast && SqlTypeRules.TrySplit(cast.TargetType, out string name, out _, out _) &&
                        related.Contains(SqlDefinitionBinder.DomainKey(name)) ||
                    expression is SqlJsonFunctionExpression json && json.Returning is { } returning &&
                        SqlTypeRules.TrySplit(returning, out string result, out _, out _) && related.Contains(SqlDefinitionBinder.DomainKey(result)))
                { return true; }
                foreach (var child in SqlPlanner.Children(expression))
                {
                    if (ReferencesType(child)) { return true; }
                }
                return false;
            }
        }

        bool ContainsLabel(string? text)
        {
            if (text is null || !text.Contains(literal, StringComparison.Ordinal)) { return false; }
            foreach (var token in new TokenLexer(text, SqlLanguageProfile.Instance.ToLexerOptions()))
            {
                if (token.Type == TokenType.String && token.Value.SequenceEqual(literal)) { return true; }
            }
            return false;
        }

        void Refuse(string subject) => throw new SqlExecutionException(SqlDefinitionBinder.DependencyCode,
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.EnumRenameDependent, oldLabel, type.Name, subject));
    }
}
