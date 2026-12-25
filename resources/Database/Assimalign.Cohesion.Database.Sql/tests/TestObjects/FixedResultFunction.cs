namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>
/// An application aggregate that returns one fixed value, whatever type the statement planned for it.
/// </summary>
internal sealed class FixedResultFunction : SqlAggregateFunction
{
    private readonly SqlValue _result;

    internal FixedResultFunction(string name, SqlValue result)
        : base(name, [SqlType.AnyElement], SqlType.AnyElement)
    {
        _result = result;
    }

    protected override SqlAggregateAccumulator CreateAccumulatorCore(scoped in SqlFunctionContext context)
    {
        return new Accumulator(_result);
    }

    private sealed class Accumulator : SqlAggregateAccumulator
    {
        private readonly SqlValue _result;

        internal Accumulator(SqlValue result)
        {
            _result = result;
        }

        protected override void AddCore(scoped in SqlArguments arguments)
        {
        }

        protected override SqlValue FinishCore()
        {
            return _result;
        }
    }
}
