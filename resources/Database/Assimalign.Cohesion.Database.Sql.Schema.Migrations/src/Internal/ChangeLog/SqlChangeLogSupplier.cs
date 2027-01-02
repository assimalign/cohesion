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
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var bootstrap = receipts.FirstOrDefault(receipt => receipt.Name == SqlChangeLogHistory.CreateTableScript);
            // Only the first build needs the live catalog. Subsequent builds go straight to the rows.
            var existing = bootstrap is { IsComplete: true } ? null :
                await SqlSchemaSupplier.BaseTablesAsync(session, token).ConfigureAwait(false);
            bool exists = existing is null || existing.TryGetValue("dbo", out var dbo) && dbo.Contains(SqlChangeLogHistory.Table);
            var history = await SqlChangeLogHistory.ReadAsync(session, receipts, exists, token).ConfigureAwait(false);
            if (mode == SqlProvisioningMode.Verify && bootstrap is { IsComplete: false })
            { throw SqlSchemaTransition.Failure("CS03202", ErrorMessages.ChangeLogTableInterrupted); }
            var steps = SqlChangeLogPlanner.Plan(log, history, mode, token);
            if (steps.Count == 0 && bootstrap is not { IsComplete: false }) { return []; }
            if (mode == SqlProvisioningMode.Verify)
            {
                throw SqlSchemaTransition.Failure("CS03103", ErrorMessages.ChangeLogDrift,
                    string.Join(", ", steps.Select(step => step.ChangeSet.Id)));
            }

            var scripts = new List<SqlScript>(steps.Count + 1);
            if (bootstrap is not { IsComplete: true })
            {
                scripts.Add(new(SqlChangeLogHistory.CreateTableScript, SqlChangeLogHistory.CreateTable));
            }
            foreach (var step in steps)
            {
                token.ThrowIfCancellationRequested();
                scripts.Add(SqlChangeLogHistory.Render(step));
            }
            await SqlChangeLogRehearsal.CheckAsync(session.Database, log, collation, bootstrap is null ? existing : null, token)
                .ConfigureAwait(false);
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
