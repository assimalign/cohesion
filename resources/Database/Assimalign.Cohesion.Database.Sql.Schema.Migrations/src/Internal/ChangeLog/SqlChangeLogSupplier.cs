using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Plans and rehearses the change log before the engine runs any script for this database.
/// </summary>
internal static class SqlChangeLogSupplier
{
    internal static async ValueTask<IReadOnlyList<SqlScript>> SupplyAsync(SqlDatabaseSession session,
        IReadOnlyList<SqlScriptReceipt> receipts, SqlChangeLog log, SqlProvisioningMode mode, Collation? collation,
        SqlSchema? declaration = null, CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var bootstrap = receipts.FirstOrDefault(receipt => receipt.Name == SqlChangeLogHistory.CreateTableScript);
            // One catalog query covers both bootstrap and the first adoption decision.
            // Once a log is established, go straight to the history rows.
            bool exists = bootstrap is { IsComplete: true };
            bool? hasObjects = null;
            if (!exists) { (exists, hasObjects) = await SqlMigrationCatalog.InspectAsync(session, token).ConfigureAwait(false); }
            var history = await SqlChangeLogHistory.ReadAsync(session, receipts, exists, token).ConfigureAwait(false);
            if (mode == SqlProvisioningMode.Verify && bootstrap is { IsComplete: false })
            { throw SqlSchemaTransition.Failure("CS03202", ErrorMessages.ChangeLogTableInterrupted); }
            var steps = SqlChangeLogPlanner.Plan(log, history, mode, token);
            if (mode == SqlProvisioningMode.Verify && steps.Count != 0)
            {
                throw SqlSchemaTransition.Failure("CS03103", ErrorMessages.ChangeLogDrift,
                    string.Join(", ", steps.Select(step => step.ChangeSet.Id)));
            }

            SqlCompiledSchema? desired;
            try { desired = declaration?.Compile(); }
            catch (SqlSchemaValidationException error) { throw SqlChangeLogRehearsal.DeclarationFailed(error); }
            if (desired is not null) { SqlSchemaSupplier.CheckReserved(desired); }
            (string Checksum, string Digest)? check = desired is null ? null : (SqlChangeChecksum.Compute(log), desired.Hash);
            if (steps.Count == 0 && bootstrap is not { IsComplete: false } &&
                (check is null || history.CompletedChecks?.Contains(check.Value) == true))
            { return []; }

            var scripts = new List<SqlScript>(steps.Count + 2);
            foreach (var step in steps)
            {
                token.ThrowIfCancellationRequested();
                scripts.Add(SqlChangeLogHistory.Render(step));
            }
            await SqlChangeLogRehearsal.CheckAsync(session.Database, log, collation, desired, token).ConfigureAwait(false);
            if (mode == SqlProvisioningMode.Verify) { return []; }

            // A bootstrap receipt may be automatic, or survive a crash before adoption.
            // Only an apply receipt or durable adoption rules out a first log.
            if (steps.Count > 0 && history.Pending is null && history.Records.Count == 0 &&
                (hasObjects ?? (await SqlMigrationCatalog.InspectAsync(session, token).ConfigureAwait(false)).HasObjects))
            {
                int count = await SqlChangeAdoption.FindAsync(session, log, receipts, collation, token).ConfigureAwait(false);
                if (count > 0)
                {
                    scripts.RemoveRange(0, count);
                    scripts.Insert(0, SqlChangeLogHistory.Adopt(steps[0].Run, steps, count, token));
                }
            }
            if (bootstrap is not { IsComplete: true }) { scripts.Insert(0, SqlChangeLogHistory.Bootstrap); }
            if (check is { } pair)
            {
                if (history.LastRun == long.MaxValue)
                { throw SqlSchemaTransition.Failure("CS03201", ErrorMessages.ChangeRunExhausted, "schema"); }
                scripts.Add(SqlChangeLogHistory.Check(history.LastRun + 1, pair.Checksum, pair.Digest));
            }
            return scripts;
        }
        catch (DatabaseException error) when (error is SqlSchemaMigrationException or DatabaseParseException ||
            error.Diagnostics is [{ Code: { } code }, ..] && code.StartsWith("CS01", StringComparison.Ordinal))
        {
            string message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.ChangeLogFailure,
                session.Database.Engine.Name, session.Database.Name, error.Message);
            throw new SqlSchemaMigrationException(message, error.Diagnostics, error);
        }
    }
}
