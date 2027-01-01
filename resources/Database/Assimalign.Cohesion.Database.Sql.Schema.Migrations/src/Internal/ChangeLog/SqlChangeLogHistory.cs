using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Reads and writes <c>dbo.__cohesion_changes</c>, and names the scripts that carry its rows.
/// </summary>
/// <remarks>
/// Rows are only ever added. A rollback and a run-on-change add a row, so the newest row of an ID
/// says what the database holds. The script receipts in the catalog decide whether a change set ran.
/// An application can delete rows with ordinary DML, and then the build refuses the difference.
/// </remarks>
internal static class SqlChangeLogHistory
{
    internal const string Table = "__cohesion_changes";
    internal const string Prefix = "cl1.";
    internal const int MaximumAuthorLength = 128;

    /// <summary>
    /// The script that creates the table. It is a script of its own, so a change set that resumes
    /// does not depend on whether the table already existed when it first started.
    /// </summary>
    internal const string CreateTableScript = "cl1.log";

    internal const string CreateTable = """
        CREATE TABLE dbo.__cohesion_changes (
            position BIGINT NOT NULL,
            run BIGINT NOT NULL,
            id VARCHAR(96) NOT NULL,
            author VARCHAR(128),
            comment TEXT,
            checksum VARCHAR(80) NOT NULL,
            outcome VARCHAR(16) NOT NULL,
            applied_at TIMESTAMP WITH TIME ZONE NOT NULL,
            version VARCHAR(64) NOT NULL,
            schema_digest VARCHAR(64),
            body TEXT NOT NULL,
            rollback_body TEXT,
            PRIMARY KEY (position)
        );
        """;

    /// <summary>
    /// Reads the newest row of every change set and reconciles the rows with the <c>cl1.</c> receipts.
    /// </summary>
    /// <param name="session">The borrowed session of the supplier.</param>
    /// <param name="receipts">All recorded scripts of the database.</param>
    /// <param name="token">Cancels the read.</param>
    /// <returns>The records by ID, ignoring case. Empty when the database has no change log yet.</returns>
    /// <exception cref="SqlSchemaMigrationException">A row and its receipt disagree (<c>CS03201</c>).</exception>
    internal static ValueTask<IReadOnlyDictionary<string, SqlChangeRecord>> ReadAsync(SqlDatabaseSession session,
        IReadOnlyList<SqlScriptReceipt> receipts, CancellationToken token)
        => throw new NotImplementedException(string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.ChangeLogNotBuilt, nameof(ReadAsync)));

    /// <summary>
    /// Names the script of a step: <c>cl1.&lt;run&gt;.apply.&lt;id&gt;</c> or <c>cl1.&lt;run&gt;.undo.&lt;id&gt;</c>.
    /// </summary>
    /// <param name="step">The step.</param>
    /// <returns>A name of at most 126 characters that an error message can show as it is.</returns>
    internal static string ScriptName(SqlChangeStep step)
        => throw new NotImplementedException(string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.ChangeLogNotBuilt, nameof(ScriptName)));

    /// <summary>
    /// Writes the script of a step. The last statement inserts the row, so the statement receipt that
    /// completes the script is also the one that records the change.
    /// </summary>
    /// <param name="step">The step.</param>
    /// <returns>The script. Its text depends only on the step, so that it can resume.</returns>
    internal static SqlScript Render(SqlChangeStep step)
        => throw new NotImplementedException(string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.ChangeLogNotBuilt, nameof(Render)));
}
