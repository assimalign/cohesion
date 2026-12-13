using System;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Language;

public static partial class SqlExpressionRenderer
{
    /// <summary>Renders transaction control as canonical SQL without a terminator.</summary>
    /// <param name="query">The parsed transaction control.</param>
    /// <returns>The canonical transaction statement.</returns>
    /// <exception cref="ArgumentNullException">The query is null.</exception>
    public static string Render(SqlTransactionExpression query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.CommandType == SqlQueryCommandType.SetConstraints)
        {
            string selection = query.ConstraintNames.Count == 0 ? "ALL" : string.Join(", ", query.ConstraintNames.Select(
                name => name.SchemaName is { } schema ? Identifier(schema) + "." + Identifier(name.Name) : Identifier(name.Name)));
            return "SET CONSTRAINTS " + selection + (query.DeferConstraints ? " DEFERRED" : " IMMEDIATE");
        }
        string command = query.CommandType switch
        {
            SqlQueryCommandType.Begin => "BEGIN",
            SqlQueryCommandType.SetTransaction => "SET TRANSACTION",
            SqlQueryCommandType.Commit => "COMMIT",
            SqlQueryCommandType.Rollback => "ROLLBACK",
            SqlQueryCommandType.Savepoint => "SAVEPOINT",
            SqlQueryCommandType.ReleaseSavepoint => "RELEASE SAVEPOINT",
            SqlQueryCommandType.RollbackToSavepoint => "ROLLBACK TO SAVEPOINT",
            _ => "DISCARD ALL",
        };
        if (query.SavepointName is { } name) { return command + " \"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""; }
        return command + (query.IsolationLevels.Count == 0 ? "" : " " + string.Join(", ", query.IsolationLevels.Select(level =>
            "ISOLATION LEVEL " + (level switch
            {
                SqlTransactionIsolationLevel.ReadUncommitted => "READ UNCOMMITTED",
                SqlTransactionIsolationLevel.ReadCommitted => "READ COMMITTED",
                SqlTransactionIsolationLevel.RepeatableRead => "REPEATABLE READ",
                _ => "SERIALIZABLE",
            }))));
    }
}
