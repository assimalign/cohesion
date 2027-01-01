using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Runs the whole log on an empty database in memory before the real one changes.
/// </summary>
/// <remarks>
/// The engine itself is the judge, so nothing here interprets SQL. The rehearsal needs the registered
/// types and functions of the real engine, and a log that creates every object it uses.
/// </remarks>
internal static class SqlChangeLogRehearsal
{
    /// <summary>
    /// Runs every change set and compares the resulting catalog with the declared schema.
    /// </summary>
    /// <param name="engine">The engine whose types, functions and collation the rehearsal borrows.</param>
    /// <param name="log">The declared log.</param>
    /// <param name="schema">The declared schema, or null when the database declares none.</param>
    /// <param name="token">Cancels the rehearsal.</param>
    /// <returns>A task that completes when the log runs and agrees with the schema.</returns>
    /// <exception cref="SqlSchemaMigrationException">
    /// A change set fails on an empty database, or the log does not produce the declared schema. The
    /// diagnostics list the differences.
    /// </exception>
    internal static ValueTask CheckAsync(SqlDatabaseEngine engine, SqlChangeLog log, SqlSchema? schema,
        CancellationToken token)
        => throw new NotImplementedException(string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.ChangeLogNotBuilt, nameof(CheckAsync)));

    /// <summary>
    /// Finds how much of the log an existing database without a change log already has.
    /// </summary>
    /// <param name="session">A session on the real database.</param>
    /// <param name="log">The declared log.</param>
    /// <param name="token">Cancels the rehearsal.</param>
    /// <returns>
    /// The change sets to record as adopted: the log up to the first point where the rehearsed catalog
    /// equals the real one.
    /// </returns>
    /// <exception cref="SqlSchemaMigrationException">No point of the log matches the database.</exception>
    internal static ValueTask<IReadOnlyList<SqlChangeSet>> FindAdoptedAsync(SqlDatabaseSession session, SqlChangeLog log,
        CancellationToken token)
        => throw new NotImplementedException(string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.ChangeLogNotBuilt, nameof(FindAdoptedAsync)));
}
