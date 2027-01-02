using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Reads and writes <c>dbo.__cohesion_changes</c>, and names the scripts that carry its rows.
/// </summary>
/// <remarks>
/// Each execution adds a row. Only rows with complete script receipts count for planning.
/// An application can delete rows with ordinary DML, so check every execution on startup.
/// </remarks>
internal readonly record struct SqlChangeLogHistory(IReadOnlyDictionary<string, SqlChangeRecord> Records,
    long LastRun, (long Run, string Id)? Pending)
{
    internal const string Table = "__cohesion_changes";
    internal const string Prefix = "cl1.";
    internal const int MaximumAuthorLength = 128;

    /// <summary>
    /// The script that creates the table. It is a script of its own, so a change set that resumes
    /// does not depend on whether the table already existed when it first started.
    /// </summary>
    internal const string CreateTableScript = "cl1.log";

    internal static string CreateTable { get; } = """
        CREATE TABLE dbo.__cohesion_changes (
            position BIGINT NOT NULL,
            run BIGINT NOT NULL,
            id VARCHAR(96) NOT NULL,
            author VARCHAR(128),
            comment TEXT,
            checksum VARCHAR(80) NOT NULL,
            outcome VARCHAR(16) NOT NULL,
            applied_at TIMESTAMP WITH TIME ZONE NOT NULL,
            schema_digest VARCHAR(64),
            body TEXT NOT NULL,
            rollback_body TEXT,
            PRIMARY KEY (position)
        );
        """.ReplaceLineEndings("\n");

    internal static async ValueTask<SqlChangeLogHistory> ReadAsync(SqlDatabaseSession session,
        IReadOnlyList<SqlScriptReceipt> receipts, bool exists, CancellationToken token = default)
    {
        var unmatched = new Dictionary<string, SqlScriptReceipt>(StringComparer.OrdinalIgnoreCase);
        var records = new Dictionary<string, SqlChangeRecord>(StringComparer.OrdinalIgnoreCase);
        SqlScriptReceipt? bootstrap = null;
        (long Run, string Id)? pending = null;
        long lastRun = 0;
        foreach (var receipt in receipts)
        {
            token.ThrowIfCancellationRequested();
            if (!receipt.Name.StartsWith(Prefix, StringComparison.Ordinal)) { continue; }
            if (receipt.Name == CreateTableScript)
            {
                bootstrap = receipt;
                continue;
            }
            var step = Parse(receipt.Name);
            if (!unmatched.TryAdd(receipt.Name, receipt) || !receipt.IsComplete && pending is not null)
            { throw Invalid(receipt.Name); }
            if (!receipt.IsComplete) { pending = step; }
            lastRun = Math.Max(lastRun, step.Run);
        }

        if (bootstrap is not { IsComplete: true } && unmatched.Count != 0)
        { throw Invalid(unmatched.Keys.First()); }
        if (!exists) { return new(records, lastRun, pending); }

        // A row consumes exactly one receipt, including older executions of the same ID.
        // The SQL bodies are needed only for a future rollback.
        await using var rows = await ReadHeadersAsync(session, unmatched, token).ConfigureAwait(false);
        await foreach (var row in rows.GetRowsAsync(token).ConfigureAwait(false))
        {
            if (row.GetValue(2) is not string id) { throw Invalid(Table); }
            if (row.GetValue(0) is not long position || position <= 0 ||
                row.GetValue(1) is not long run || row.GetValue(3) is not string checksum ||
                row.GetValue(4) is not string text || !Enum.TryParse<SqlChangeOutcome>(text, out var outcome) ||
                outcome.ToString() != text || !Enum.IsDefined(outcome) ||
                !unmatched.Remove(ScriptName(run, id), out var receipt))
            { throw Invalid(id); }

            // The INSERT and its data receipt can be durable before catalog completion.
            // Keep the preceding record so a retry renders the same outcome.
            if (!receipt.IsComplete) { continue; }
            // Read in execution order. Only a rollback lets the next run take a new place.
            long first = records.TryGetValue(id, out var previous) && previous.Outcome != SqlChangeOutcome.RolledBack
                ? previous.FirstPosition : position;
            records[id] = new(position, run, id, checksum, outcome) { FirstPosition = first };
        }
        foreach (var receipt in unmatched.Values)
        {
            if (receipt.IsComplete) { throw Invalid(receipt.Name); }
        }
        if (bootstrap is not { IsComplete: true }) { throw Invalid(Table); }
        return new(records, lastRun, pending);
    }

    private static async ValueTask<DatabaseResultSet> ReadHeadersAsync(SqlDatabaseSession session,
        Dictionary<string, SqlScriptReceipt> unmatched, CancellationToken token = default)
    {
        const string headers = "SELECT position, run, id, checksum, outcome FROM dbo.__cohesion_changes ORDER BY position";
        try { return (DatabaseResultSet)await session.ExecuteAsync(headers, cancellationToken: token).ConfigureAwait(false); }
        catch (DatabaseException error) when (error.Diagnostics is [{ Code: { } code }, ..] &&
            code.StartsWith("CS01", StringComparison.Ordinal))
        {
            // A handwritten cl1.log receipt need not have created a readable history table.
            var invalid = Invalid(unmatched.Keys.FirstOrDefault() ?? Table);
            throw new SqlSchemaMigrationException(invalid.Message, invalid.Diagnostics, error);
        }
    }

    private static SqlSchemaMigrationException Invalid(string name)
        => SqlSchemaTransition.Failure("CS03201", ErrorMessages.ChangeHistoryInvalid, name);

    private static (long Run, string Id) Parse(string name)
    {
        // IDs may themselves contain dots. Require the canonical decimal run spelling.
        string[] parts = name.Split('.', 4);
        if (parts.Length != 4 || parts[2] != "apply" ||
            !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long run) ||
            run <= 0 || !SqlChangeLogBuilder.IsValidId(parts[3]) ||
            ScriptName(run, parts[3]) != name)
        { throw Invalid(name); }
        return (run, parts[3]);
    }

    private static string ScriptName(long run, string id)
        => FormattableString.Invariant($"cl1.{run}.apply.{id}");

    internal static SqlScript Render(SqlChangeStep step)
    {
        var change = step.ChangeSet;
        string checksum = SqlChangeChecksum.Compute(change.Sql);
        string sql = string.Create(CultureInfo.InvariantCulture,
            $"{change.Sql}\n;\n" +
            $"INSERT INTO dbo.__cohesion_changes (position, run, id, author, comment, checksum, outcome, applied_at, body, rollback_body)\n" +
            $"SELECT COALESCE(MAX(position), 0) + 1, {step.Run}, {Literal(change.Id)}, {Literal(change.Author)}, " +
            $"{Literal(change.Comment)}, '{checksum}', '{step.Outcome}', CURRENT_TIMESTAMP, " +
            $"{Literal(change.Sql)}, {Literal(change.RollbackSql)}\nFROM dbo.__cohesion_changes;\n");

        // An open quote or block comment can consume the separator and even expose
        // semicolons inside the quoted body. Check the exact final range as well as the count.
        int original = 0, combined = 0;
        Range last = default;
        SqlScriptSplitter.Split(change.Sql, _ => original++);
        SqlScriptSplitter.Split(sql, range => { combined++; last = range; });
        if (original == 0 || combined != original + 1 ||
            last.Start.Value != change.Sql.Length + 2 || last.End.Value != sql.Length - 2)
        { throw SqlSchemaTransition.Failure("CS03101", ErrorMessages.ChangeScriptInvalid, change.Id); }
        return new SqlScript(ScriptName(step.Run, change.Id), sql);
    }

    private static string Literal(string? value) => value is null ? "NULL" : "'" + value.Replace("'", "''") + "'";
}
