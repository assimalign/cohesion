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
/// Order is part of the log. Add new change sets at the end, and leave a change set that a database
/// already recorded as it is. To split a long log, pass the builder to a method per release.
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
        if (id.Length > MaximumIdLength || id.Any(char.IsControl))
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
    /// Undoes the newest recorded change sets that this log does not declare, with the rollback SQL
    /// that the database recorded for them.
    /// </summary>
    /// <remarks>
    /// Without this call, an older program leaves the changes of a newer one in place and starts.
    /// With it, starting the older program returns the database to that program's log. Data that
    /// only the newer changes hold is lost.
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

    internal SqlChangeLog Build()
        => new(_changeSets.Select(changeSet => changeSet.Build()).ToArray(), _allowsRollback);

    private sealed class DebugView
    {
        public DebugView(SqlChangeLogBuilder value) => _ = value;
    }
}
