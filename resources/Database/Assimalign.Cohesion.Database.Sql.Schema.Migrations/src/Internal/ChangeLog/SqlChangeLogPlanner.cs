using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Plans the interrupted step, any rollback and finally the declared changes against the restored state.
/// </summary>
internal static class SqlChangeLogPlanner
{
    internal static List<SqlChangeStep> Plan(SqlChangeLog log, SqlChangeLogHistory history,
        SqlProvisioningMode mode = SqlProvisioningMode.Apply, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var steps = new List<SqlChangeStep>();
        var declared = log.ChangeSets.ToDictionary(change => change.Id, StringComparer.OrdinalIgnoreCase);
        var records = new Dictionary<string, SqlChangeRecord>(history.Records, StringComparer.OrdinalIgnoreCase);
        if (history.Pending is { } pending)
        {
            string id = pending.Argument;
            if (pending.IsRollback)
            {
                if (mode == SqlProvisioningMode.Verify)
                { throw SqlSchemaTransition.Failure("CS03202", ErrorMessages.RollbackInterrupted, id); }
                if (!records.TryGetValue(id, out var latest)) { throw SqlChangeLogHistory.Invalid(id); }
                var undo = SqlChangeRollback.From(latest, pending.Position);
                steps.Add(undo.Step(pending.Run, id, pending.Kind == "revert"));
                Restore(records, id, undo);
            }
            else
            {
                if (!declared.TryGetValue(id, out var change))
                { throw SqlSchemaTransition.Failure("CS03202", ErrorMessages.ChangeSetInterruptedMissing, id); }
                if (mode == SqlProvisioningMode.Verify)
                { throw SqlSchemaTransition.Failure("CS03202", ErrorMessages.ChangeSetInterrupted, id); }
                // Only the receipt has the original spelling if the INSERT has not committed.
                steps.Add(new(pending.Run, Outcome(records.GetValueOrDefault(id)), change with { Id = id }));
            }
        }

        var missing = records.Values.Where(r => !declared.ContainsKey(r.Id)).MinBy(r => r.FirstPosition);
        if (missing is not null)
        {
            // A repeatable view may first run after a column it needs on a fresh installation.
            var later = records.Values.Where(r => r.FirstPosition > missing.FirstPosition &&
                declared.TryGetValue(r.Id, out var change) && !change.RunsOnChange)
                .MinBy(r => r.FirstPosition);
            if (later is not null)
            { throw SqlSchemaTransition.Failure("CS03201", ErrorMessages.ChangeSetMissing, missing.Id, declared[later.Id].Id); }
        }
        if (log.AllowsRollback)
        { RollBack(records, declared, missing?.FirstPosition, history, steps, token); }

        bool leaveNewerChanges = missing is not null && !log.AllowsRollback;
        foreach (var change in log.ChangeSets)
        {
            token.ThrowIfCancellationRequested();
            if (history.Pending is { Kind: "apply" } resume &&
                StringComparer.OrdinalIgnoreCase.Equals(resume.Argument, change.Id)) { continue; }
            var record = records.GetValueOrDefault(change.Id);
            if (record is not null)
            {
                if (record.Checksum == change.Checksum) { continue; }
                if (!change.RunsOnChange)
                { throw SqlSchemaTransition.Failure("CS03201", ErrorMessages.ChangeSetChanged, change.Id); }
                if (leaveNewerChanges) { continue; }
            }
            else if (leaveNewerChanges)
            {
                // An older log may leave newer changes in place only if it adds no new changes.
                throw SqlSchemaTransition.Failure("CS03201", ErrorMessages.ChangeSetMissing, missing!.Id, change.Id);
            }
            steps.Add(new(NextRun(history, change.Id), Outcome(record), change));
        }
        return steps;
    }

    private static SqlChangeOutcome Outcome(SqlChangeRecord? record)
        => record is null ? SqlChangeOutcome.Applied : SqlChangeOutcome.Reapplied;

    private static long NextRun(SqlChangeLogHistory history, string id)
        => history.LastRun == long.MaxValue
            ? throw SqlSchemaTransition.Failure("CS03201", ErrorMessages.ChangeRunExhausted, id)
            : history.LastRun + 1;

    private static void Restore(Dictionary<string, SqlChangeRecord> records, string id, SqlChangeRollback undo)
    {
        if (undo.Previous is null) { records.Remove(id); }
        else { records[id] = undo.Previous; }
    }

    private static void RollBack(Dictionary<string, SqlChangeRecord> records, Dictionary<string, SqlChangeSet> declared,
        long? firstMissing, SqlChangeLogHistory history, List<SqlChangeStep> steps, CancellationToken token)
    {
        if (history.Pending is { Kind: "apply" } apply)
        {
            // The resumed change will be the newest execution and match this log, so the walk stops there.
            if (firstMissing is null) { return; }
            throw SqlSchemaTransition.Failure("CS03202", ErrorMessages.ChangeSetInterrupted, apply.Argument);
        }

        const int limit = 10;
        var targets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        bool ShouldUndo(SqlChangeRecord record)
        {
            if (firstMissing is long start && record.Position >= start) { return true; }
            if (record.Outcome != SqlChangeOutcome.Reapplied) { return false; }

            // Extend the rollback only through consecutive edits of known earlier texts.
            // Find the nearest matching execution once per ID, even for interleaved edits.
            if (!targets.TryGetValue(record.Id, out long target))
            {
                string checksum = declared[record.Id].Checksum;
                var match = record;
                while (match is not null && match.Checksum != checksum)
                {
                    token.ThrowIfCancellationRequested();
                    match = match.Previous;
                }
                if (match is null) { return false; }
                target = match.Position;
                targets.Add(record.Id, target);
            }
            return record.Position > target;
        }

        // Merge the per-ID histories newest first. Stop a group when the next
        // execution belongs to another ID, even if we will undo this ID again.
        var newest = new PriorityQueue<SqlChangeRecord, long>(records.Values.Select(r => (r, -r.Position)));
        var missing = new List<string>();
        while (newest.TryDequeue(out var latest, out _) && ShouldUndo(latest))
        {
            token.ThrowIfCancellationRequested();
            long run = NextRun(history, latest.Id);
            var first = latest;
            while (first.Previous is { } previous &&
                (!newest.TryPeek(out var next, out _) || previous.Position > next.Position) && ShouldUndo(previous))
            {
                token.ThrowIfCancellationRequested();
                first = previous;
            }
            var undo = new SqlChangeRollback(first.Position, first.Previous, latest.RollbackSource);
            if (undo.Previous is null && undo.Source is null)
            {
                missing.Add(latest.Id);
                if (missing.Count > limit) { break; }
                continue;
            }
            steps.Add(undo.Step(run, latest.Id, revert: undo.Previous is not null));
            Restore(records, latest.Id, undo);
            if (undo.Previous is { } restored)
            { newest.Enqueue(restored, -restored.Position); }
        }
        if (missing.Count > 0)
        {
            string message = missing.Count > limit ? ErrorMessages.RollbackMissingMore : ErrorMessages.RollbackMissing;
            throw SqlSchemaTransition.Failure("CS03105", message, string.Join(", ", missing.Take(limit)));
        }
    }
}
