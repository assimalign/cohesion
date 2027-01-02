using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations;

/// <summary>
/// Declares the ordered change sets of one database.
/// </summary>
/// <remarks>
/// Give each change set a permanent ID. Pending changes run in declaration order, after any
/// interrupted change. Adding one in the middle leaves later completed changes in place.
/// When work is pending, the whole log must run on an empty database in memory first.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlChangeLogBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class SqlChangeLogBuilder
{
    // A script name holds 128 characters. "cl1.<run>.apply." takes up to 30 of them.
    internal const int MaximumIdLength = 96;

    private readonly List<SqlChangeSetBuilder> _changeSets = [];
    private readonly HashSet<string> _ids = new(StringComparer.OrdinalIgnoreCase);
    private bool _allowsRollback;

    internal SqlChangeLogBuilder()
    {
    }

    /// <summary>
    /// Declares the next change set.
    /// </summary>
    /// <param name="id">
    /// The permanent name of the change set, at most 96 characters. It is unique in the database,
    /// ignoring case.
    /// </param>
    /// <returns>The change set builder.</returns>
    /// <exception cref="ArgumentException">
    /// The ID is blank, too long, already declared or contains a control character.
    /// </exception>
    public SqlChangeSetBuilder ChangeSet(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!IsValidId(id))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ChangeSetIdInvalid, MaximumIdLength), nameof(id));
        }
        if (!_ids.Add(id))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ChangeSetDuplicate, id), nameof(id));
        }
        var changeSet = new SqlChangeSetBuilder(id);
        _changeSets.Add(changeSet);
        return changeSet;
    }

    /// <summary>
    /// Requests rollback of newer recorded changes that this log omits.
    /// </summary>
    /// <remarks>
    /// Rollback is not built yet. When there is something to undo, this call stops the build
    /// before any script runs. Otherwise it has no effect. Omit the call to leave newer changes
    /// in place. A missing change followed by a recorded change still in the log is always refused.
    /// </remarks>
    public void AllowRollback() => _allowsRollback = true;

    /// <summary>
    /// Refuses a change set without SQL as soon as the declaring callback returns.
    /// </summary>
    /// <exception cref="InvalidOperationException">A change set has no SQL.</exception>
    internal void EnsureComplete()
    {
        foreach (var changeSet in _changeSets)
        {
            if (!changeSet.HasSql)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ChangeSetEmpty, changeSet.Id));
            }
        }
    }

    internal static bool IsValidId(string id)
        => !string.IsNullOrWhiteSpace(id) && id.Length <= MaximumIdLength && !id.Any(char.IsControl);

    internal SqlChangeLog Build()
        => new(_changeSets.Select(changeSet => changeSet.Build()).ToArray(), _allowsRollback);

    private sealed class DebugView
    {
        public DebugView(SqlChangeLogBuilder value) => _ = value;
    }
}
