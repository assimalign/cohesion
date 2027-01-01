using System;
using System.Globalization;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Computes the checksum that says whether a recorded change set was edited.
/// </summary>
internal static class SqlChangeChecksum
{
    /// <summary>
    /// The version of the algorithm. It leads the stored value, so that a later algorithm can still
    /// verify old rows with the one that wrote them.
    /// </summary>
    internal const string Version = "1:";

    /// <summary>
    /// Hashes the tokens of a change set with SHA-256. Comments and white space between tokens do not
    /// count. The text of string literals and quoted identifiers does.
    /// </summary>
    /// <param name="sql">The SQL of the change set.</param>
    /// <returns>The version and the hash.</returns>
    internal static string Compute(string sql)
        => throw new NotImplementedException(string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.ChangeLogNotBuilt, nameof(Compute)));
}
