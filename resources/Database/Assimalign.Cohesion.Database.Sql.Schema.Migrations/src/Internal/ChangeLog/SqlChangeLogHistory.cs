using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Reads and writes <c>dbo.__cohesion_changes</c>, and names the scripts that carry its rows.
/// </summary>
/// <remarks>
/// Each execution adds a row. An adoption takes effect as soon as all its rows commit.
/// An application can delete rows with ordinary DML, so check every execution on startup.
/// </remarks>
internal readonly record struct SqlChangeLogHistory(IReadOnlyDictionary<string, SqlChangeRecord> Records,
    long LastRun, (long Run, string Id)? Pending, IReadOnlySet<(string Checksum, string Digest)>? CompletedChecks = null)
{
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
        (long Run, string Id)? pending = null;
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
                case "apply" when !receipt.IsComplete:
                    if (pending is not null) { throw Invalid(receipt.Name); }
                    pending = (step.Run, step.Argument);
                    break;
                case "adopt":
                    if (!adoptions.TryAdd(step.Run, step)) { throw Invalid(receipt.Name); }
                    break;
                case "check":
                    if (!checkRuns.Add(step.Run)) { throw Invalid(receipt.Name); }
                    break;
            }
            lastRun = Math.Max(lastRun, step.Run);
        }

        if (bootstrap is not { IsComplete: true } && scripts.Count != 0)
        { throw Invalid(scripts.Keys.First()); }
        CheckBootstrap(exists, bootstrap);
        if (!exists) { return new(records, lastRun, pending); }

        var adopted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long? adoptedRun = null;
        await using var rows = await ReadHeadersAsync(session, scripts, token).ConfigureAwait(false);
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
                if (!scripts.Remove(SqlChangeScriptName.Apply(run, id), out var receipt))
                { throw Invalid(id); }
                // Recreate an interrupted INSERT from the preceding state, even if its row is durable.
                if (!receipt.IsComplete) { continue; }
            }
            // Read in execution order. Only a rollback lets the next run take a new place.
            long first = records.TryGetValue(id, out var previous) && previous.Outcome != SqlChangeOutcome.RolledBack
                ? previous.FirstPosition : position;
            records[id] = new(position, run, id, checksum, outcome) { FirstPosition = first };
        }
        foreach (var receipt in scripts.Values)
        {
            if (receipt.IsComplete || adoptedRun is { } run && receipt.Name == adoptions[run].Name)
            { throw Invalid(receipt.Name); }
        }
        return new(records, lastRun, pending, completedChecks);
    }

    private static async ValueTask<DatabaseResultSet> ReadHeadersAsync(SqlDatabaseSession session,
        Dictionary<string, SqlScriptReceipt> unmatched, CancellationToken token = default)
    {
        const string headers = "SELECT position, run, id, checksum, outcome, schema_digest FROM dbo.__cohesion_changes ORDER BY position";
        try { return (DatabaseResultSet)await session.ExecuteAsync(headers, cancellationToken: token).ConfigureAwait(false); }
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

    internal static string Migration(long revision, string body, string digest)
        => string.Create(CultureInfo.InvariantCulture,
            $"INSERT INTO dbo.__cohesion_changes (position, run, id, checksum, outcome, applied_at, schema_digest, body)\n" +
            $"SELECT COALESCE(MAX(position), 0) + 1, COALESCE(MAX(run), 0) + 1, 'schema:{revision}', " +
            $"'{SqlChangeChecksum.Compute(body)}', 'Migrated', CURRENT_TIMESTAMP, '{digest}', {Literal(body)}\n" +
            $"FROM dbo.__cohesion_changes;\n");

    internal static SqlScript Check(long run, string checksum, string digest)
        => new(SqlChangeScriptName.Check(run, digest), string.Create(CultureInfo.InvariantCulture,
            $"INSERT INTO dbo.__cohesion_changes (position, run, id, checksum, outcome, applied_at, schema_digest)\n" +
            $"SELECT COALESCE(MAX(position), 0) + 1, {run}, 'schema', '{checksum}', 'Checked', CURRENT_TIMESTAMP, '{digest}'\n" +
            $"FROM dbo.__cohesion_changes;\n"));

    internal static SqlScript Adopt(long run, IReadOnlyList<SqlChangeStep> steps, int count, CancellationToken token = default)
    {
        var sql = new StringBuilder("INSERT INTO dbo.__cohesion_changes " +
            "(position, run, id, author, comment, checksum, outcome, applied_at, body, rollback_body)\n");
        sql.Append(CultureInfo.InvariantCulture,
            $"SELECT h.last_pos + v.n, {run}, v.id, v.author, v.comment, v.checksum, 'Adopted', CURRENT_TIMESTAMP, v.body, v.rollback_body\n");
        sql.Append("FROM (SELECT COALESCE(MAX(position), 0) AS last_pos FROM dbo.__cohesion_changes) h\nCROSS JOIN (VALUES\n");
        for (int index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var change = steps[index].ChangeSet;
            if (index > 0) { sql.Append(",\n"); }
            sql.Append(CultureInfo.InvariantCulture,
                $"({index + 1}, {Literal(change.Id)}, {Literal(change.Author)}, {Literal(change.Comment)}, '{change.Checksum}', {Literal(change.Sql)}, {Literal(change.RollbackSql)})");
        }
        sql.Append(") AS v(n, id, author, comment, checksum, body, rollback_body);\n");
        return new(SqlChangeScriptName.Adopt(run, count), sql.ToString());
    }

    internal static SqlScript Render(SqlChangeStep step)
    {
        var change = step.ChangeSet;
        string sql = string.Create(CultureInfo.InvariantCulture,
            $"{change.Sql}\n;\n" +
            $"INSERT INTO dbo.__cohesion_changes (position, run, id, author, comment, checksum, outcome, applied_at, body, rollback_body)\n" +
            $"SELECT COALESCE(MAX(position), 0) + 1, {step.Run}, {Literal(change.Id)}, {Literal(change.Author)}, " +
            $"{Literal(change.Comment)}, '{change.Checksum}', '{step.Outcome}', CURRENT_TIMESTAMP, " +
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
        return new SqlScript(SqlChangeScriptName.Apply(step.Run, change.Id), sql);
    }

    private static string Literal(string? value) => value is null ? "NULL" : "'" + value.Replace("'", "''") + "'";
}
