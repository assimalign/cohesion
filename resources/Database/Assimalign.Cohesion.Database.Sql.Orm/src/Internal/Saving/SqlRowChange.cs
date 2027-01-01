using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Describes what a save does with a row. The entities that share the row also share its change.
/// </summary>
internal sealed class SqlRowChange
{
    public SqlRowChange(SqlRowAction action, SqlOrmTable table, IEnumerable<(string Column, object? Value)> key, string subject, bool isExpected)
    {
        Action = action;
        Table = table;
        Key = [.. key];
        Subject = subject;
        IsExpected = isExpected;
    }

    public SqlRowAction Action { get; }

    public SqlOrmTable Table { get; }

    /// <summary>
    /// Gets the columns that identify the row with their values as they are sent.
    /// </summary>
    public IReadOnlyList<(string Column, object? Value)> Key { get; }

    /// <summary>
    /// Gets the columns that have to have these values before the change, because an entity was read with them.
    /// </summary>
    public List<(string Column, object? Value)> Versions { get; } = [];

    /// <summary>
    /// Gets the other columns to write with their values as they are sent.
    /// </summary>
    public Dictionary<string, object?> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets what an error message calls the row: the entity class or the relationship.
    /// </summary>
    public string Subject { get; }

    /// <summary>
    /// Gets whether the save fails when the row is not there.
    /// </summary>
    public bool IsExpected { get; }

    /// <summary>
    /// Gets the changes that have to wait for this one.
    /// </summary>
    public List<SqlRowChange> Followers { get; } = [];

    /// <summary>
    /// Gets or sets how many changes this one still waits for.
    /// </summary>
    public int Waiting { get; set; }

    public void Precede(SqlRowChange? other)
    {
        if (other is not null && other != this)
        {
            Followers.Add(other);
            other.Waiting++;
        }
    }

    public override string ToString() => $"{Action} {Table.FullName} ({string.Join(", ", Key.Select(part => part.Value))})";
}
