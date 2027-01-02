using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Plans a build from the last completed execution of each ID and any interruption.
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

        long latest = 0;
        foreach (var change in log.ChangeSets)
        {
            token.ThrowIfCancellationRequested();
            var record = history.Records.GetValueOrDefault(change.Id);
            if (record?.Outcome == SqlChangeOutcome.RolledBack) { record = null; }
            if (record is not null) { latest = Math.Max(latest, record.Position); }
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
            }
            if (history.LastRun == long.MaxValue)
            { throw SqlSchemaTransition.Failure("CS03201", ErrorMessages.ChangeRunExhausted, change.Id); }
            steps.Add(new(history.LastRun + 1, outcome, change));
        }

        foreach (var record in history.Records.Values)
        {
            token.ThrowIfCancellationRequested();
            if (record.Outcome == SqlChangeOutcome.RolledBack || declared.Contains(record.Id)) { continue; }
            if (record.Position < latest)
            { throw SqlSchemaTransition.Failure("CS03201", ErrorMessages.ChangeSetMissing, record.Id); }
            if (log.AllowsRollback)
            { throw SqlSchemaTransition.Failure("CS03105", ErrorMessages.ChangeRollbackUnavailable, record.Id); }
        }
        return steps;
    }
}
