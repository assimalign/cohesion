using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal static class QueryRunner
{
    public static async ValueTask<ToolPanel> ExecuteAsync(
        WireSession session, QueryRequest request, Action<QueryExpression, bool> statementCompleted, CancellationToken cancellationToken = default)
    {
        QueryParser parser = CreateParser(request.Language);
        var views = new List<ToolView>();
        var messages = new List<ToolMessage>();
        bool stopped = false;
        int number = 0;
        foreach (ScriptStatement statement in ScriptSplitter.Split(request, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            number++;
            if (stopped)
            {
                messages.Add(new ToolMessage(ToolMessageSeverity.Info, $"Statement {number} skipped", Range: statement.Range));
                continue;
            }

            long start = Stopwatch.GetTimestamp();
            var diagnostics = new List<ToolMessage>();
            long? affected = null;
            string? error = null;
            QueryExpression? expression = null;
            bool succeeded = false;
            try
            {
                QueryStatement parsed = parser.Parse(statement.Text);
                expression = parsed.Expression;
                AddDiagnostics(diagnostics, statement, parsed.Diagnostics);

                // The server decides whether to accept the statement. Its diagnostics may
                // include binder errors the local parser cannot see, or omit source offsets.
                StatementResult result = await RunStatementAsync(session, statement.Text, expression,
                    $"statement-{number}", cancellationToken).ConfigureAwait(false);
                affected = result.AffectedCount >= 0 ? result.AffectedCount : null;
                if (result.Table is not null)
                {
                    views.Add(result.Table);
                }

                foreach (ProtocolDiagnostic diagnostic in result.Diagnostics)
                {
                    var severity = diagnostic.Severity == ProtocolDiagnosticSeverity.Error
                        ? ToolMessageSeverity.Error : ToolMessageSeverity.Warning;
                    diagnostics.Add(Message(statement, severity,
                        diagnostic.Code, diagnostic.Message, diagnostic.Start, diagnostic.End));
                }

                succeeded = true;
            }
            catch (Exception exception) when (WireSession.IsFailure(exception)
                || exception is ArgumentException or InvalidOperationException or FormatException
                || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                error = WireSession.Describe(exception);
                AddDiagnostics(diagnostics, statement, exception switch
                {
                    SqlClientException sql => sql.Diagnostics,
                    DocumentClientException documents => documents.Diagnostics,
                    GraphClientException graph => graph.Diagnostics,
                    DatabaseClientException client => client.Diagnostics,
                    _ => [],
                });
                stopped = !request.ContinueOnError;
            }
            finally
            {
                if (expression is not null)
                {
                    statementCompleted(expression, succeeded);
                }
            }

            string status = error is null ? $"Statement {number} succeeded" : $"Statement {number} failed. {error}";
            messages.Add(new ToolMessage(error is null ? ToolMessageSeverity.Info : ToolMessageSeverity.Error, status,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds, affected, statement.Range));
            messages.AddRange(diagnostics.Distinct());
        }

        if (number == 0)
        {
            messages.Add(new ToolMessage(ToolMessageSeverity.Info, "No statements to run."));
        }

        views.Add(new MessagesView(messages));
        return new ToolPanel(Guid.NewGuid().ToString("N"), $"{session.Database} results", views);
    }

    internal static string QuoteIdentifier(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    internal static QueryParser CreateParser(string language) => language switch
    {
        "sql" => new SqlQueryParser(),
        "oql" => new OqlQueryParser(),
        "gql" => new GqlQueryParser(),
        _ => throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.QueryTargetInvalid),
    };

    private static void AddDiagnostics(List<ToolMessage> items, ScriptStatement statement, IEnumerable<Diagnostic> diagnostics)
    {
        foreach (var diagnostic in Diagnostics(statement, diagnostics))
        {
            string text = diagnostic.Code is null ? diagnostic.Text : $"{diagnostic.Code} {diagnostic.Text}";
            items.Add(new ToolMessage(diagnostic.Severity, text, Range: diagnostic.Range));
        }
    }

    internal static IEnumerable<LanguageDiagnostic> Diagnostics(ScriptStatement statement, IEnumerable<Diagnostic> diagnostics)
    {
        foreach (Diagnostic diagnostic in diagnostics)
        {
            ToolMessageSeverity severity = diagnostic.Severity switch
            {
                DiagnosticSeverity.Error => ToolMessageSeverity.Error,
                DiagnosticSeverity.Warning => ToolMessageSeverity.Warning,
                _ => ToolMessageSeverity.Info,
            };
            yield return new LanguageDiagnostic(Range(statement, diagnostic.Start, diagnostic.End),
                severity, diagnostic.Message ?? "", diagnostic.Code);
        }
    }

    private static ToolMessage Message(ScriptStatement statement, ToolMessageSeverity severity,
        string? code, string? message, int? start, int? end)
    {
        return new ToolMessage(severity, code is null ? message ?? "" : $"{code} {message}", Range: Range(statement, start, end));
    }

    private static TextRange Range(ScriptStatement statement, int? start, int? end)
    {
        TextRange range = statement.Range;
        if (start.HasValue)
        {
            int first = Math.Clamp(start.Value, 0, statement.Text.Length);
            int last = Math.Clamp(end ?? first, first, statement.Text.Length);
            range = new TextRange(range.Start + first, range.Start + last);
        }

        return range;
    }

    private static async ValueTask<StatementResult> RunStatementAsync(WireSession session, string text,
        QueryExpression expression, string tableId, CancellationToken cancellationToken = default)
    {
        if (session.Model == DatabaseModel.Sql)
        {
            SqlConnection sql = await session.ConnectAsync<SqlConnection>(cancellationToken).ConfigureAwait(false);
            // ExecuteAsync discards rows. The current QueryAsync also preserves the affected
            // count of a mutation with RETURNING. Dispatch once, never replay a write.
            if (expression is not (SqlQueryExpression { CommandType: SqlQueryCommandType.Select or SqlQueryCommandType.Explain }
                or SqlInsertExpression { Returning: not null } or SqlUpdateExpression { Returning: not null }
                or SqlDeleteExpression { Returning: not null } or SqlMergeExpression { Returning: not null }))
            {
                long count = await sql.ExecuteAsync(text, cancellationToken: cancellationToken).ConfigureAwait(false);
                return new StatementResult(null, count, []);
            }

            SqlResultSet rows = await sql.QueryAsync(text, cancellationToken: cancellationToken).ConfigureAwait(false);
            TableView? table = ReadTable(tableId, rows.Columns.Select(c => Column(c.Name, c.Type)), rows,
                static (row, index) => row[index] is { } value ? ValueFormatter.Format(value) : null, cancellationToken);
            return new StatementResult(table, rows.AffectedCount, rows.Diagnostics);
        }

        if (session.Model == DatabaseModel.Documents)
        {
            DocumentConnection documents = await session.ConnectAsync<DocumentConnection>(cancellationToken).ConfigureAwait(false);
            DocumentResultSet rows = await documents.QueryAsync(text, cancellationToken: cancellationToken).ConfigureAwait(false);
            TableView? table = rows.IsDocumentQuery
                ? ReadTable(tableId, [new TableColumn("Document", "Json")], rows.Documents,
                    static (item, _) => ValueFormatter.Pretty(item), cancellationToken)
                : ReadTable(tableId, rows.Columns.Select(c => Column(c.Name, c.Type)), rows,
                    static (row, index) => row.IsMissing(index) ? "MISSING" : row[index] is { } value ? ValueFormatter.Format(value) : null, cancellationToken);
            return new StatementResult(table, rows.AffectedCount, []);
        }

        GraphConnection graph = await session.ConnectAsync<GraphConnection>(cancellationToken).ConfigureAwait(false);
        // Use the parsed shape instead of guessing from strings or keywords inside comments.
        if (expression is GqlQueryExpression { IsExplain: false, Projections: [{ Expression: GqlVariableExpression }] } query
            && query.Stages is [GqlMatchStage, .., GqlReturnStage]
            && query.Stages.All(stage => stage is GqlMatchStage or GqlFilterStage or GqlReturnStage { IsWith: false }))
        {
            GraphPathResult paths = graph.QueryPathsAsync(text, cancellationToken: cancellationToken);
            var values = new List<string[]>();
            int total = 0;
            // Drain the exchange to verify its terminal path count and keep the session usable.
            await foreach (GraphPath path in paths.ConfigureAwait(false))
            {
                total++;
                if (total <= TableView.MaxRetainedRows)
                {
                    values.Add([total.ToString(CultureInfo.InvariantCulture), ValueFormatter.FormatPath(path)]);
                }
            }

            return new StatementResult(new TableView(tableId, [new("#", "Int32", TableColumnAlignment.Right), new("path", "Path")],
                values, total), -1, paths.Diagnostics);
        }

        GraphResultSet result = await graph.QueryAsync(text, cancellationToken: cancellationToken).ConfigureAwait(false);
        TableView? resultTable = ReadTable(tableId, result.Columns.Select(c => Column(c.Name, c.Type)), result,
            static (row, index) => row[index] is { } value ? ValueFormatter.Format(value) : null, cancellationToken);
        return new StatementResult(resultTable, result.AffectedCount, result.Diagnostics);
    }

    private static TableColumn Column(string name, DatabaseType type)
        => new(name, type.ToString(), type is >= DatabaseType.Int8 and <= DatabaseType.Decimal
            ? TableColumnAlignment.Right : TableColumnAlignment.Left);

    private static TableView? ReadTable<T>(string id, IEnumerable<TableColumn> columns, IReadOnlyList<T> source,
        Func<T, int, string?> format, CancellationToken cancellationToken)
    {
        TableColumn[] metadata = [.. columns];
        if (metadata.Length == 0)
        {
            return null;
        }

        List<int>? nullCells = null;
        var rows = new string[Math.Min(source.Count, TableView.MaxRetainedRows)][];
        for (int index = 0; index < rows.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = new string[metadata.Length];
            for (int column = 0; column < metadata.Length; column++)
            {
                string? value = format(source[index], column);
                if (value is null)
                {
                    (nullCells ??= []).Add(index * metadata.Length + column);
                }
                row[column] = value ?? ValueFormatter.Format(null);
            }

            rows[index] = row;
        }

        return new TableView(id, metadata, rows, source.Count) { NullCells = nullCells };
    }

    private sealed record StatementResult(TableView? Table, long AffectedCount, IReadOnlyList<ProtocolDiagnostic> Diagnostics);
}
