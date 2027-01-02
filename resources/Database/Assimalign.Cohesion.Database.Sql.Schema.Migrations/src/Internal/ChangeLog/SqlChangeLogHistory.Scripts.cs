using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

internal readonly partial record struct SqlChangeLogHistory
{
    // These bytes must stay identical across library versions. The engine checks
    // the original receipt on recovery and again before using any stored SQL.
    internal IEnumerable<SqlScript> Originals(IReadOnlyList<SqlChangeStep> steps, CancellationToken token = default)
    {
        var supplied = new HashSet<long>();
        bool adoption = false;
        foreach (var step in steps)
        {
            if (step.Rollback is not { } undo) { continue; }
            foreach (var source in new[] { undo.Previous, step.Revert ? null : undo.Source })
            {
                token.ThrowIfCancellationRequested();
                if (source is null || !supplied.Add(source.Position)) { continue; }
                if (source.Outcome != SqlChangeOutcome.Adopted)
                {
                    yield return Render(source.Original());
                }
                else if (!adoption)
                {
                    // One receipt covers the entire adoption, including rows since undone.
                    var adopted = Rows.Where(row => row.Outcome == SqlChangeOutcome.Adopted)
                        .Select(row => row.Original()).ToArray();
                    yield return Adopt(source.Run, adopted, adopted.Length, token);
                    adoption = true;
                }
            }
        }
    }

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
                $"({index + 1}, {Literal(change.Id)}, {Literal(change.Author)}, {Literal(change.Comment)}, {Literal(change.Checksum)}, {Literal(change.Sql)}, {Literal(change.RollbackSql)})");
        }
        sql.Append(") AS v(n, id, author, comment, checksum, body, rollback_body);\n");
        return new(SqlChangeScriptName.Adopt(run, count), sql.ToString());
    }

    internal static SqlScript Render(SqlChangeStep step)
        => new(step.Name, Text(step.Run, step.Outcome, step.ChangeSet));

    internal static void CheckRollback(string id, string rollback)
        => Text(1, SqlChangeOutcome.RolledBack, new(id, null, null, rollback, null, false));

    // Apply, undo and revert all use these same bytes across library versions.
    private static string Text(long run, SqlChangeOutcome outcome, SqlChangeSet change)
    {
        string sql = string.Create(CultureInfo.InvariantCulture,
            $"{change.Sql}\n;\n" +
            $"INSERT INTO dbo.__cohesion_changes (position, run, id, author, comment, checksum, outcome, applied_at, body, rollback_body)\n" +
            $"SELECT COALESCE(MAX(position), 0) + 1, {run}, {Literal(change.Id)}, {Literal(change.Author)}, " +
            $"{Literal(change.Comment)}, {Literal(change.Checksum)}, '{outcome}', CURRENT_TIMESTAMP, " +
            $"{Literal(change.Sql)}, {Literal(change.RollbackSql)}\nFROM dbo.__cohesion_changes;\n");

        // An open quote or block comment can consume the separator and even expose
        // semicolons inside the quoted body. Check the exact final range as well as the count.
        int original = 0, combined = 0;
        Range last = default;
        SqlScriptSplitter.Split(change.Sql, _ => original++);
        SqlScriptSplitter.Split(sql, range => { combined++; last = range; });
        if (original == 0 && outcome != SqlChangeOutcome.RolledBack || combined != original + 1 ||
            last.Start.Value != change.Sql.Length + 2 || last.End.Value != sql.Length - 2)
        {
            throw SqlSchemaTransition.Failure("CS03101", outcome == SqlChangeOutcome.RolledBack
                ? ErrorMessages.RollbackScriptInvalid : ErrorMessages.ChangeScriptInvalid, change.Id);
        }
        return sql;
    }

    private static string Literal(string? value) => value is null ? "NULL" : "'" + value.Replace("'", "''") + "'";
}
