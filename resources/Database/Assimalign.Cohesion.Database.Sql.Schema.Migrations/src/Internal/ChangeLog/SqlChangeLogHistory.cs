using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Reads and writes <c>dbo.__cohesion_changes</c>, and names the scripts that carry its rows.
/// </summary>
/// <remarks>
/// Each execution adds a row. An adoption takes effect as soon as all its rows commit.
/// An application can delete rows with ordinary DML, so check every execution on startup.
/// </remarks>
internal readonly partial record struct SqlChangeLogHistory(IReadOnlyDictionary<string, SqlChangeRecord> Records,
    long LastRun, SqlChangeScriptName? Pending, IReadOnlySet<(string Checksum, string Digest)>? CompletedChecks = null)
{
    // Replay needs the entire sequence, including executions that later disappeared from Records.
    internal IReadOnlyList<SqlChangeRecord> Rows { get; init; } = [];

    internal const string Table = "__cohesion_changes";
    internal const string Prefix = "cl1.";
    internal const int MaximumAuthorLength = 128;

    /// <summary>
    /// The script that creates the table. It is a script of its own, so a change set that resumes
    /// does not depend on whether the table already existed when it first started.
    /// </summary>
    internal const string CreateTableScript = Prefix + "log";

    internal static string CreateTable { get; } = """
        CREATE TABLE dbo.__cohesion_changes (
            position BIGINT NOT NULL,
            run BIGINT NOT NULL,
            id VARCHAR(96) NOT NULL,
            author VARCHAR(128),
            comment TEXT,
            checksum VARCHAR(80),
            outcome VARCHAR(16) NOT NULL,
            applied_at TIMESTAMP WITH TIME ZONE NOT NULL,
            schema_digest VARCHAR(64),
            body TEXT,
            rollback_body TEXT,
            PRIMARY KEY (position)
        );
        """.ReplaceLineEndings("\n");

    internal static SqlScript Bootstrap => new(CreateTableScript, CreateTable);

    internal static bool OwnsDatabase(IReadOnlyList<SqlScriptReceipt> receipts)
        => receipts.Any(receipt => receipt.Name.StartsWith(Prefix, StringComparison.Ordinal) && receipt.Name != CreateTableScript);

    // The CREATE TABLE and completion of cl1.log commit together. Check this
    // before querying columns that an unrelated table need not have.
    internal static void CheckBootstrap(bool exists, SqlScriptReceipt? bootstrap)
    {
        if (exists && bootstrap is not { IsComplete: true })
        { throw SqlSchemaTransition.Failure("CS03201", ErrorMessages.ChangeTableUnowned); }
        if (!exists && bootstrap is { IsComplete: true }) { throw Invalid(Table); }
    }

    internal static async ValueTask<SqlChangeLogHistory> ReadAsync(SqlDatabaseSession session,
        IReadOnlyList<SqlScriptReceipt> receipts, bool exists, CancellationToken token = default)
    {
        var scripts = new Dictionary<string, SqlScriptReceipt>(StringComparer.OrdinalIgnoreCase);
        var adoptions = new Dictionary<long, SqlChangeScriptName>();
        var checkRuns = new HashSet<long>();
        var records = new Dictionary<string, SqlChangeRecord>(StringComparer.OrdinalIgnoreCase);
        SqlScriptReceipt? bootstrap = null;
        var rollbacks = new Dictionary<(long Run, string Id), PriorityQueue<SqlChangeScriptName, long>>();
        var history = new List<SqlChangeRecord>();
        SqlChangeScriptName? pending = null;
        HashSet<(string, string)>? completedChecks = null;
        long lastRun = 0;
        foreach (var receipt in receipts)
        {
            token.ThrowIfCancellationRequested();
            if (receipt.Name.StartsWith(SqlSchemaTransition.Prefix, StringComparison.Ordinal) && !receipt.IsComplete)
            { throw SqlSchemaTransition.Failure("CS03202", ErrorMessages.AutomaticChangeInterrupted, receipt.Name); }
            if (!receipt.Name.StartsWith(Prefix, StringComparison.Ordinal)) { continue; }
            if (receipt.Name == CreateTableScript)
            {
                bootstrap = receipt;
                continue;
            }
            var step = SqlChangeScriptName.Parse(receipt.Name);
            if (!scripts.TryAdd(receipt.Name, receipt)) { throw Invalid(receipt.Name); }
            switch (step.Kind)
            {
                case "undo" or "revert":
                    var key = (step.Run, step.Argument);
                    if (!rollbacks.TryGetValue(key, out var queue)) { rollbacks.Add(key, queue = new()); }
                    queue.Enqueue(step, -step.Position);
                    break;
                case "adopt":
                    if (!adoptions.TryAdd(step.Run, step)) { throw Invalid(receipt.Name); }
                    break;
                case "check":
                    if (!checkRuns.Add(step.Run)) { throw Invalid(receipt.Name); }
                    break;
            }
            if (!receipt.IsComplete && (step.Kind == "apply" || step.IsRollback))
            {
                if (pending is not null) { throw Invalid(receipt.Name); }
                pending = step;
            }
            lastRun = Math.Max(lastRun, step.Run);
        }

        if (bootstrap is not { IsComplete: true } && scripts.Count != 0)
        { throw Invalid(scripts.Keys.First()); }
        CheckBootstrap(exists, bootstrap);
        if (!exists) { return new(records, lastRun, pending); }

        var adopted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long? adoptedRun = null;
        await using var rows = await ReadRowsAsync(session, scripts, token).ConfigureAwait(false);
        await foreach (var row in rows.GetRowsAsync(token).ConfigureAwait(false))
        {
            if (row.GetValue(2) is not string id) { throw Invalid(Table); }
            if (row.GetValue(0) is not long position || position <= 0 ||
                row.GetValue(1) is not long run || run <= 0 ||
                row.GetValue(4) is not string text || !Enum.TryParse<SqlChangeOutcome>(text, out var outcome) ||
                outcome.ToString() != text || !Enum.IsDefined(outcome))
            { throw Invalid(id); }
            lastRun = Math.Max(lastRun, run);
            if (outcome == SqlChangeOutcome.Migrated) { continue; }
            if (row.GetValue(3) is not string checksum) { throw Invalid(id); }
            if (outcome == SqlChangeOutcome.Checked)
            {
                if (id != "schema" || row.GetValue(5) is not string digest) { throw Invalid(id); }
                string name = SqlChangeScriptName.Check(run, digest);
                if (!scripts.Remove(name, out var receipt) || receipt.Name != name) { throw Invalid(id); }
                if (receipt.IsComplete) { (completedChecks ??= []).Add((checksum, digest)); }
                continue;
            }
            records.TryGetValue(id, out var previous);
            if (row.GetValue(6) is not string body || string.IsNullOrWhiteSpace(body)) { throw Invalid(id); }
            var record = new SqlChangeRecord(position, run, id, checksum, outcome, body,
                row.GetValue(7) as string, row.GetValue(8) as string, row.GetValue(9) as string, previous);
            if (outcome == SqlChangeOutcome.RolledBack)
            {
                // The same ID can recur within a run. Each row consumes the largest
                // remaining position, even if its INSERT committed just before a stop.
                if (previous is null || !rollbacks.TryGetValue((run, id), out var queue) ||
                    !queue.TryDequeue(out var undo, out _) || !scripts.Remove(undo.Name, out var receipt))
                { throw Invalid(id); }
                var restored = previous.At(undo.Position).Previous;
                if (undo.Kind == "revert" && restored is null) { throw Invalid(id); }
                if (!receipt.IsComplete) { continue; }
                if (restored is null) { records.Remove(id); }
                else { records[id] = restored; }
                history.Add(record);
                continue;
            }
            if (outcome == SqlChangeOutcome.Adopted)
            {
                // The one INSERT is atomic. Its rows count even if the catalog receipt lags.
                adoptedRun ??= run;
                if (adoptedRun != run || !adoptions.TryGetValue(run, out var adoption) ||
                    !SqlChangeLogBuilder.IsValidId(id) || !adopted.Add(id) || adopted.Count > adoption.RowCount)
                { throw Invalid(id); }
                if (adopted.Count == adoption.RowCount) { scripts.Remove(adoption.Name); }
            }
            else
            {
                // The engine matches exact names. Resupplying a case-edited ID would
                // otherwise start a fresh script instead of checking the existing receipt.
                string name = SqlChangeScriptName.Apply(run, id);
                if (!scripts.Remove(name, out var receipt) || receipt.Name != name) { throw Invalid(id); }
                // Recreate an interrupted INSERT from the preceding state, even if its row is durable.
                if (!receipt.IsComplete) { continue; }
            }
            if ((outcome == SqlChangeOutcome.Reapplied) != (previous is not null)) { throw Invalid(id); }
            records[id] = record;
            history.Add(record);
        }
        foreach (var receipt in scripts.Values)
        {
            if (receipt.IsComplete || adoptedRun is { } run && receipt.Name == adoptions[run].Name)
            { throw Invalid(receipt.Name); }
        }
        return new(records, lastRun, pending, completedChecks) { Rows = history };
    }

    private static async ValueTask<DatabaseResultSet> ReadRowsAsync(SqlDatabaseSession session,
        Dictionary<string, SqlScriptReceipt> unmatched, CancellationToken token = default)
    {
        const string query = "SELECT position, run, id, checksum, outcome, schema_digest, " +
            "body, rollback_body, author, comment FROM dbo.__cohesion_changes ORDER BY position";
        try { return (DatabaseResultSet)await session.ExecuteAsync(query, cancellationToken: token).ConfigureAwait(false); }
        catch (DatabaseException error) when (error.Diagnostics is [{ Code: { } code }, ..] &&
            code.StartsWith("CS01", StringComparison.Ordinal))
        {
            // A handwritten cl1.log receipt need not have created a readable history table.
            var invalid = Invalid(unmatched.Keys.FirstOrDefault() ?? Table);
            throw new SqlSchemaMigrationException(invalid.Message, invalid.Diagnostics, error);
        }
    }

    internal static SqlSchemaMigrationException Invalid(string name)
        => SqlSchemaTransition.Failure("CS03201", ErrorMessages.ChangeHistoryInvalid, name);
}
