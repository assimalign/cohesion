using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Sql.Orm;

/// <summary>
/// Describes a column that refers to the key of another row.
/// </summary>
public sealed class SqlOrmForeignKey
{
    internal SqlOrmForeignKey(SqlOrmColumn column, SqlOrmColumn targetColumn, SqlOrmNavigation navigation, string defaultName)
    {
        Column = column;
        TargetColumn = targetColumn;
        Navigation = navigation;
        DefaultName = defaultName;
    }

    /// <summary>
    /// Gets the column with the reference.
    /// </summary>
    public SqlOrmColumn Column { get; }

    /// <summary>
    /// Gets the key column of the other table.
    /// </summary>
    public SqlOrmColumn TargetColumn { get; }

    /// <summary>
    /// Gets the navigation that leads to the row with the key.
    /// </summary>
    public SqlOrmNavigation Navigation { get; }

    /// <summary>
    /// Gets the name of the column without a chosen name. The columns of a join table are named after it.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal string DefaultName { get; }

    /// <inheritdoc />
    public override string ToString() => $"{Column.Name} -> {TargetColumn.Table.FullName}";
}
