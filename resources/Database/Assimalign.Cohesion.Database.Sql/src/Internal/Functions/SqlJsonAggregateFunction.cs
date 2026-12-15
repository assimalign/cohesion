namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Collects JSON elements or object members in an ordinary aggregate state.</summary>
[System.Diagnostics.DebuggerDisplay("{Name,nq}")]
internal sealed class SqlJsonAggregateFunction : SqlAggregateFunction
{
    internal SqlJsonAggregateFunction(SqlJsonConstructor constructor)
        : base(constructor.Name, constructor.IsObject ? [SqlType.Any, SqlType.Any] : [SqlType.Any], constructor.Result,
            SqlNullBehavior.CalledOnNullInput)
    {
        Constructor = constructor;
    }

    internal SqlJsonConstructor Constructor { get; }

    protected override SqlAggregateAccumulator CreateAccumulatorCore(scoped in SqlFunctionContext context)
        => new Accumulator(Constructor, context);

    internal static void ReleaseState(SqlAggregateAccumulator accumulator)
    {
        if (accumulator is Accumulator json) { json.Release(); }
    }

    private sealed class Accumulator : SqlAggregateAccumulator
    {
        private readonly SqlJsonConstructorWriter _writer;
        private readonly bool _isObject;
        private bool _hasInput;

        internal Accumulator(SqlJsonConstructor constructor, in SqlFunctionContext context)
        {
            _writer = new SqlJsonConstructorWriter(constructor, context.CancellationToken);
            _isObject = constructor.IsObject;
        }

        protected override void AddCore(scoped in SqlArguments arguments)
        {
            _hasInput = true;
            if (_isObject) { _writer.AddPair(arguments[0], arguments[1], 0); }
            else { _writer.AddItem(arguments[0], 0); }
        }

        protected override SqlValue FinishCore() => _hasInput ? _writer.Finish() : SqlValue.Null;

        internal void Release() => _writer.Dispose();
    }
}
