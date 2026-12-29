namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The bound plan produced by <see cref="SqlPlanner"/>: the AST resolved against the
/// catalog into executable shape. Transient probe costing chooses physical access
/// paths after binding without changing the executor seam or persisted catalog.
/// Every scalar expression a plan evaluates is a <see cref="SqlBoundExpression"/> the
/// planner compiled once; the executor never resolves a name or a collation per row.
/// </summary>
internal abstract record SqlPlan
{
    // Set once before publication, including cached view bodies.
    // Keep the three byte slots shared by all plans, including costed CTAS sources.
    private byte _features;
    // An empty summary is a valid result of binding. A missing one is an executor defect.
    internal SqlValueSpillMode ValueSpillMode
    {
        get => field != SqlValueSpillMode.Unbound ? field
            : throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.StatementUsageMissing);
        private set;
    }
    internal SqlStatementUsage StatementUsage
    {
        get;
        set
        {
            field = value;
            ValueSpillMode = SqlStatementBinding.Mode(value);
        }
    }
    internal bool ContainsLike
    {
        get => (_features & 4) != 0;
        set => _features = (byte)((_features & ~4) | (value ? 4 : 0));
    }
    internal bool ContainsRecursion
    {
        get => (_features & 1) != 0;
        set => _features = (byte)((_features & ~1) | (value ? 1 : 0));
    }
    internal bool ContainsJsonPath
    {
        get => (_features & 2) != 0;
        set => _features = (byte)((_features & ~2) | (value ? 2 : 0));
    }
    // What a write evaluates for its rows, which is SET, ON CONFLICT or RETURNING, may read the table it writes.
    internal bool WriteReadsTarget
    {
        get => (_features & 8) != 0;
        set => _features = (byte)((_features & ~8) | (value ? 8 : 0));
    }
    internal bool ContainsSequences => this is SqlSequenceScopePlan;
    internal SqlSequenceUsage? SequenceUsage => (this as SqlSequenceScopePlan)?.Usage;
}
