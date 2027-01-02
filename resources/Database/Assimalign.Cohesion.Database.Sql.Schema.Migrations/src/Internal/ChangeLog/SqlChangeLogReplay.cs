using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Tries the actual execution order, including past rollbacks, against an empty database.
/// A failed attempt can have committed a prefix, so retry on a fresh database.
/// </summary>
internal static class SqlChangeLogReplay
{
    internal static async ValueTask CheckAsync(SqlDatabase database, Collation? collation, SqlChangeLog log,
        SqlChangeLogHistory history, List<SqlChangeStep> steps, CancellationToken token = default)
    {
        if (history.Rows.Count == 0 || !Required(log, history, steps)) { return; }

        var scripts = new List<SqlScript>(history.Rows.Count + steps.Count);
        foreach (var row in history.Rows)
        {
            token.ThrowIfCancellationRequested();
            scripts.Add(new(FormattableString.Invariant($"history.{row.Position}"), row.Body));
        }
        foreach (var step in steps) { scripts.Add(new(step.Name, step.ChangeSet.Sql)); }

        while (true)
        {
            token.ThrowIfCancellationRequested();
            var builder = SqlChangeLogRehearsal.Builder(database, "replay");
            builder.AddDatabase(database.Name, db =>
            {
                db.DefaultCollation = collation;
                db.Scripts((_, _, _) => new(scripts));
            });
            try
            {
                await using var engine = await builder.BuildAsync(token).ConfigureAwait(false);
                return;
            }
            catch (SqlScriptException error)
            {
                token.ThrowIfCancellationRequested();
                string? name = SqlChangeLogRehearsal.FailedScript(error, database, scripts.Select(s => s.Name));
                int index = scripts.FindIndex(script => script.Name == name);
                if (index < 0) { throw; }
                if (index < history.Rows.Count)
                {
                    // An old application function may no longer exist. Without a
                    // new rollback, retain the ordinary declaration rehearsal.
                    if (!steps.Any(step => step.Rollback is not null && step.Run > history.LastRun)) { return; }
                    throw Failure(ErrorMessages.HistoryReplayFailed, history.Rows[index].Id, error);
                }

                int pending = index - history.Rows.Count;
                var step = steps[pending];
                if (step.Revert && step.Run > history.LastRun && step.Rollback is { Source: not null } undo)
                {
                    // Replacing a view can fail when it loses a column. Try a
                    // drop first only here, since a dependent can forbid the drop.
                    step = undo.Step(step.Run, step.ChangeSet.Id, revert: false);
                    steps[pending] = step;
                    scripts[index] = new(step.Name, step.ChangeSet.Sql);
                    continue;
                }
                throw Failure(step.Rollback is null ? ErrorMessages.ChangeReplayFailed : ErrorMessages.RollbackFailed,
                    step.ChangeSet.Id, error);
            }
        }
    }

    private static bool Required(SqlChangeLog log, SqlChangeLogHistory history, List<SqlChangeStep> steps)
    {
        if (steps.Count == 0) { return false; }
        if (steps is [{ Rollback: not null } resume] && resume.Run <= history.LastRun) { return false; }
        if (steps.Any(step => step.Outcome != SqlChangeOutcome.Applied)) { return true; }

        // A first run before any recorded change meets a different state in
        // declaration order. Appending only at the end needs no second pass.
        bool recorded = false;
        for (int i = log.ChangeSets.Count - 1; i >= 0; i--)
        {
            if (history.Records.ContainsKey(log.ChangeSets[i].Id)) { recorded = true; }
            else if (recorded) { return true; }
        }
        return false;
    }

    private static SqlSchemaMigrationException Failure(string format, string id, SqlScriptException error)
        => new(string.Format(CultureInfo.CurrentCulture, format, id, error.Message), error.Diagnostics, error);
}
