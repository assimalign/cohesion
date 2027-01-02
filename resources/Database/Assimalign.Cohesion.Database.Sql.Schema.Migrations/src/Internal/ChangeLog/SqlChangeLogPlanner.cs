using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Plans a build from each ID's first position, latest completed execution and any interruption.
/// </summary>
internal static class SqlChangeLogPlanner
{
    internal static IReadOnlyList<SqlChangeStep> Plan(SqlChangeLog log, SqlChangeLogHistory history,
        SqlProvisioningMode mode = SqlProvisioningMode.Apply, CancellationToken token = default)
    {
        var steps = new List<SqlChangeStep>();
        var declared = log.ChangeSets.Select(change => change.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (history.Pending is { } pending)
        {
            if (!declared.Contains(pending.Id))
            { throw SqlSchemaTransition.Failure("CS03202", ErrorMessages.ChangeSetInterruptedMissing, pending.Id); }
            if (mode == SqlProvisioningMode.Verify)
            { throw SqlSchemaTransition.Failure("CS03202", ErrorMessages.ChangeSetInterrupted, pending.Id); }
        }

        SqlChangeRecord? firstMissing = null;
        foreach (var record in history.Records.Values)
        {
            token.ThrowIfCancellationRequested();
            if (record.Outcome == SqlChangeOutcome.RolledBack || declared.Contains(record.Id)) { continue; }
            if (firstMissing is null || record.FirstPosition < firstMissing.FirstPosition) { firstMissing = record; }
        }

        bool leaveNewerChanges = firstMissing is not null && !log.AllowsRollback;
        (long Position, string Id)? firstLater = null;
        string? firstNew = null;
        foreach (var change in log.ChangeSets)
        {
            token.ThrowIfCancellationRequested();
            var record = history.Records.GetValueOrDefault(change.Id);
            if (record?.Outcome == SqlChangeOutcome.RolledBack) { record = null; }
            if (firstMissing is not null && record is not null && record.FirstPosition > firstMissing.FirstPosition &&
                (firstLater is null || record.FirstPosition < firstLater.Value.Position))
            { firstLater = (record.FirstPosition, change.Id); }
            var outcome = record is null ? SqlChangeOutcome.Applied : SqlChangeOutcome.Reapplied;

            // The receipt preserves the spelling. The preceding completed row tells us
            // whether the interrupted INSERT said Applied or Reapplied.
            if (history.Pending is { } resume && StringComparer.OrdinalIgnoreCase.Equals(resume.Id, change.Id))
            {
                steps.Insert(0, new(resume.Run, outcome, change with { Id = resume.Id }));
                continue;
            }

            if (record is not null)
            {
                if (record.Checksum == SqlChangeChecksum.Compute(change.Sql)) { continue; }
                if (!change.RunsOnChange)
                { throw SqlSchemaTransition.Failure("CS03201", ErrorMessages.ChangeSetChanged, change.Id); }
                if (leaveNewerChanges) { continue; }
            }
            else if (leaveNewerChanges)
            {
                // Appending a first run would turn the omitted changes into a gap on the next start.
                firstNew ??= change.Id;
                continue;
            }
            if (history.LastRun == long.MaxValue)
            { throw SqlSchemaTransition.Failure("CS03201", ErrorMessages.ChangeRunExhausted, change.Id); }
            steps.Add(new(history.LastRun + 1, outcome, change));
        }

        if (firstMissing is not null)
        {
            string? later = firstLater?.Id ?? firstNew;
            if (later is not null)
            { throw SqlSchemaTransition.Failure("CS03201", ErrorMessages.ChangeSetMissing, firstMissing.Id, later); }
            if (log.AllowsRollback)
            { throw SqlSchemaTransition.Failure("CS03105", ErrorMessages.ChangeRollbackUnavailable, firstMissing.Id); }
        }
        return steps;
    }
}
