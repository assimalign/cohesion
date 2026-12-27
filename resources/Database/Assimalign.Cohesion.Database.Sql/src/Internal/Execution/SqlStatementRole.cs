using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Gives the minimum role for a parsed statement. Any root without an explicit rule
/// requires Owner, including new kinds of statement until their roles are decided.
/// </summary>
internal static class SqlStatementRole
{
    // Only the statement root decides admission. Operations inside expressions and
    // reads of protected relations check their own requirements at execution.
    internal static DatabaseRole Of(SqlQueryExpression statement) => statement switch
    {
        SqlSelectExpression { Locking: not null } => DatabaseRole.Writer,
        SqlSelectExpression or SqlSetOperationExpression or SqlCopyToExpression or SqlTransactionExpression => DatabaseRole.Reader,
        SqlInsertExpression or SqlUpdateExpression or SqlDeleteExpression or SqlMergeExpression => DatabaseRole.Writer,
        SqlExplainExpression explain => Of(explain.Statement),
        _ => DatabaseRole.Owner,
    };
}
