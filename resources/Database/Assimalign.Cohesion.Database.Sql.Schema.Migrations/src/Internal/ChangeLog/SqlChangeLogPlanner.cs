using System;
using System.Collections.Generic;
using System.Globalization;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Decides from the log and the recorded rows what still has to run. It reads no database, so every
/// rule is a plain unit test.
/// </summary>
internal static class SqlChangeLogPlanner
{
    /// <summary>
    /// Plans the steps of one build.
    /// </summary>
    /// <param name="log">The declared log.</param>
    /// <param name="records">The newest record of every change set.</param>
    /// <param name="receipts">All recorded scripts. An incomplete one is resumed first.</param>
    /// <returns>The steps in execution order.</returns>
    /// <remarks>
    /// <list type="number">
    /// <item>An interrupted change set comes first and keeps its name and text.</item>
    /// <item>A change set without a record runs, also when it stands before one that already ran.</item>
    /// <item>A recorded change set with other SQL is refused, or runs again when it is run-on-change.</item>
    /// <item>A record the log does not declare is refused when a declared change set ran after it.</item>
    /// <item>A newer one is undone, newest first, or left in place without <c>AllowRollback</c>.</item>
    /// </list>
    /// </remarks>
    /// <exception cref="SqlSchemaMigrationException">
    /// The log and the records contradict each other (<c>CS03201</c>), or a rollback has no recorded SQL.
    /// </exception>
    internal static IReadOnlyList<SqlChangeStep> Plan(SqlChangeLog log,
        IReadOnlyDictionary<string, SqlChangeRecord> records, IReadOnlyList<SqlScriptReceipt> receipts)
        => throw new NotImplementedException(string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.ChangeLogNotBuilt, nameof(Plan)));
}
