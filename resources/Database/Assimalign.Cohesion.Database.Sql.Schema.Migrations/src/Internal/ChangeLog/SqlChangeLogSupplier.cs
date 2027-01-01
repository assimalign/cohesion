using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Supplies the scripts that bring one database to its declared change log.
/// </summary>
internal static class SqlChangeLogSupplier
{
    /// <summary>
    /// Plans, rehearses and renders the pending change sets. The engine runs them afterwards.
    /// </summary>
    /// <param name="session">The borrowed session, used for reads only.</param>
    /// <param name="receipts">All recorded scripts of the database.</param>
    /// <param name="log">The declared log.</param>
    /// <param name="mode">Whether pending change sets run or are refused.</param>
    /// <param name="token">The build cancellation token.</param>
    /// <returns>One script per pending change set. Empty when the database is up to date.</returns>
    /// <exception cref="SqlSchemaMigrationException">The build must not change the database.</exception>
    internal static async ValueTask<IReadOnlyList<SqlScript>> SupplyAsync(SqlDatabaseSession session,
        IReadOnlyList<SqlScriptReceipt> receipts, SqlChangeLog log, SqlProvisioningMode mode, CancellationToken token)
    {
        var records = await SqlChangeLogHistory.ReadAsync(session, receipts, token).ConfigureAwait(false);
        // Step 2 adds adoption here, for a database that has tables and no change log.
        var steps = SqlChangeLogPlanner.Plan(log, records, receipts);
        // Step 2 rehearses here too when the Schema declaration differs from the newest recorded digest.
        // That is how a changed declaration without a change set is found.
        if (steps.Count == 0) { return []; }
        // Step 1 refuses pending steps in Verify mode here and names them.
        // Step 2 passes the Schema declaration. The schema supplier then returns no script.
        await SqlChangeLogRehearsal.CheckAsync(session.Database.Engine, log, schema: null, token).ConfigureAwait(false);

        var scripts = new List<SqlScript>(steps.Count + 1);
        if (!receipts.Any(receipt => receipt.IsComplete && receipt.Name == SqlChangeLogHistory.CreateTableScript))
        {
            scripts.Add(new SqlScript(SqlChangeLogHistory.CreateTableScript, SqlChangeLogHistory.CreateTable));
        }
        foreach (var step in steps) { scripts.Add(SqlChangeLogHistory.Render(step)); }
        return scripts;
    }
}
