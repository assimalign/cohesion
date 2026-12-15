using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed class SqlArrayAggregateFunction : SqlAggregateFunction
{
    internal SqlArrayAggregateFunction(DatabaseTypeInfo element)
        : base("ARRAY_AGG", [SqlType.Any], SqlType.ForStorage(new DatabaseTypeInfo(DatabaseType.Array, elementType: element)),
            SqlNullBehavior.CalledOnNullInput)
    {
    }

    protected override SqlAggregateAccumulator CreateAccumulatorCore(scoped in SqlFunctionContext context)
        => new Accumulator(ReturnType.Storage.ElementType!, SqlJsonPathExecution.ForExpression(context.CancellationToken));

    internal static void ReleaseState(SqlAggregateAccumulator accumulator)
    {
        if (accumulator is Accumulator array) { array.Release(); }
    }

    private sealed class Accumulator(DatabaseTypeInfo element, SqlJsonPathExecution work) : SqlAggregateAccumulator
    {
        private SqlArrayOperations.Result? _items;

        protected override void AddCore(scoped in SqlArguments arguments)
        {
            _items ??= new SqlArrayOperations.Result(element, work, 0);
            _items.Add(SqlBinaryValue.CopyShared(arguments[0].ToObject()));
        }

        protected override SqlValue FinishCore() => _items is null ? SqlValue.Null : SqlValue.FromObject(_items.Complete());

        internal void Release()
        {
            _items?.Dispose();
            _items = null;
        }
    }
}
