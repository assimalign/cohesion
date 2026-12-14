namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Removes a column's generation expression while preserving its stored values.</summary>
public sealed class SqlAlterDropExpressionAction : SqlAlterAction
{
    internal SqlAlterDropExpressionAction(string columnName, bool ifExists)
    {
        ColumnName = columnName;
        IfExists = ifExists;
    }

    /// <summary>Gets the column name.</summary>
    public string ColumnName { get; }

    /// <summary>Gets whether an ordinary column should be left unchanged.</summary>
    public bool IfExists { get; }
}
