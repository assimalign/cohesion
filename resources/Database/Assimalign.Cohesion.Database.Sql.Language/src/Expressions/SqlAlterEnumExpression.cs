using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// Adds a label to an enum or renames an existing label.
/// </summary>
public sealed class SqlAlterEnumExpression : SqlQueryExpression
{
    internal SqlAlterEnumExpression(string name, string newLabel, string? oldLabel, bool ifNotExists,
        string? neighbor, bool isAfter, Location location)
        : base(SqlQueryCommandType.Alter, null, location)
    {
        Name = name;
        NewLabel = newLabel;
        OldLabel = oldLabel;
        IfNotExists = ifNotExists;
        Neighbor = neighbor;
        IsAfter = isAfter;
    }

    /// <summary>
    /// Gets the type name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the added or replacement label.
    /// </summary>
    public string NewLabel { get; }

    /// <summary>
    /// Gets the label to rename, or null for ADD VALUE.
    /// </summary>
    public string? OldLabel { get; }

    /// <summary>
    /// Gets whether ADD VALUE skips an existing label.
    /// </summary>
    public bool IfNotExists { get; }

    /// <summary>
    /// Gets the positioning label, or null when no position was specified.
    /// </summary>
    public string? Neighbor { get; }

    /// <summary>
    /// Gets whether the position was specified with AFTER.
    /// </summary>
    public bool IsAfter { get; }
}
