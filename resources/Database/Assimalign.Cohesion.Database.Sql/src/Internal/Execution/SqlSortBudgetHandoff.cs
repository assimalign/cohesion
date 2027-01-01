using System;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Private control transfer out of the row sort: never crosses the SQL execution boundary.
internal sealed class SqlSortBudgetHandoff : Exception
{
    private static readonly string _message = ErrorMessages.SortBudgetHandoff;
    internal (object?[] Row, object?[] Keys)[]? Buffer { get; set; }
    internal SqlByteOrder? Order { get; }
    internal bool UseValueCodec { get; }
    internal int Count { get; }
    internal long ScratchBytes { get; }
    internal SqlExecutionException Failure { get; }
    internal SqlSortBudgetHandoff(SqlByteOrder order, long scratchBytes, SqlExecutionException failure, bool useValueCodec = false)
        : base(_message)
    { UseValueCodec = useValueCodec; Order = order; Count = order.Count; ScratchBytes = scratchBytes; Failure = failure; }

    internal SqlSortBudgetHandoff((object?[] Row, object?[] Keys)[] buffer, int count, long scratchBytes, SqlExecutionException failure)
        : base(_message)
    { Buffer = buffer; Count = count; ScratchBytes = scratchBytes; Failure = failure; }
}
