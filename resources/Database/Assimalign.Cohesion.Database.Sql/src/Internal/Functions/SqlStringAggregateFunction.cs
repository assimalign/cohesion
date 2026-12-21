using System;
using System.Text;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>PostgreSQL text aggregation, also used by ISO LISTAGG.</summary>
[global::System.Diagnostics.DebuggerDisplay("SqlStringAggregateFunction {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStringAggregateFunction.DebugView))]
internal sealed class SqlStringAggregateFunction : SqlAggregateFunction
{
    internal SqlStringAggregateFunction(string name, bool delimiter)
        : base(name, delimiter ? [SqlType.Text, SqlType.Text] : [SqlType.Text], SqlType.Text,
            nullBehavior: SqlNullBehavior.CalledOnNullInput)
    {
        Usage = name + (delimiter ? "(value, delimiter) (delimiter must be a string constant, a parameter or an enum label)" : "(value) WITHIN GROUP (ORDER BY key)");
    }

    protected override SqlAggregateAccumulator CreateAccumulatorCore(scoped in SqlFunctionContext context)
        => new Accumulator();

    internal SqlAggregateAccumulator CreateWindowAccumulator(SqlWindowMemory memory)
    {
        // Known native leaf: a fresh private accumulator, with no application creation hook.
        var accumulator = new WindowAccumulator(memory);
        accumulator.TryAttach(this);
        return accumulator;
    }

    internal static void ReleaseWindowState(SqlAggregateAccumulator accumulator)
    { if (accumulator is WindowAccumulator state) { state.ReleaseWindowState(); } }

    [global::System.Diagnostics.DebuggerDisplay("Accumulator")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStringAggregateFunction.Accumulator.DebugView))]
    internal sealed class Accumulator : SqlAggregateAccumulator
    {
        // The payload reservation pays for exactly two bytes per character. Keep the
        // first value directly and at most one short, appendable tail. The slot, state,
        // both headers and at most three spare characters fit the fixed 128 bytes.
        private string? _prefix;
        private char[]? _tail;
        private int _used;

        internal long AdditionalCharacters(scoped in SqlArguments arguments)
        {
            long length = arguments.GetString(0).Length;
            if (_prefix is not null && arguments.Count > 1 && !arguments[1].IsNull) { length += arguments.GetString(1).Length; }
            SqlBuiltinScalarFunction.CheckLength((_prefix?.Length ?? 0) + _used + length);
            return length;
        }

        // PostgreSQL varlena.c:string_agg_transfn skips NULL values and omits NULL delimiters.
        protected override void AddCore(scoped in SqlArguments arguments)
        {
            if (arguments[0].IsNull) { return; }
            int additional = (int)AdditionalCharacters(arguments);
            string value = arguments.GetString(0);
            if (_prefix is null) { _prefix = value; return; }
            if (additional == 0) { return; }
            string? delimiter = arguments.Count > 1 ? (string?)arguments[1].ToObject() : null;
            int next = _used + additional;
            // Batch short appends so they don't copy the entire result at every row.
            if (next >= 2048)
            {
                _prefix = string.Concat(_prefix, _tail.AsSpan(0, _used), delimiter, value);
                _tail = null;
                _used = 0;
                return;
            }
            if (next > (_tail?.Length ?? 0)) { Array.Resize(ref _tail, (next + 3) & ~3); }
            delimiter.AsSpan().CopyTo(_tail.AsSpan(_used));
            value.CopyTo(_tail.AsSpan(next - value.Length));
            _used = next;
        }

        protected override SqlValue FinishCore()
            => SqlValue.FromString(_used == 0 ? _prefix : string.Concat(_prefix, _tail.AsSpan(0, _used)));

        private sealed class DebugView
        {
            public DebugView(Accumulator value) { _ = value; }
        }
    }

    // Window frames reserve each builder chunk through their own ledger.
    [System.Diagnostics.DebuggerDisplay("WindowAccumulator")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(WindowAccumulator.DebugView))]
    private sealed class WindowAccumulator : SqlAggregateAccumulator
    {
        private StringBuilder? _text;
        private readonly SqlWindowMemory _memory;
        private long _bytes;

        internal WindowAccumulator(SqlWindowMemory memory) { _memory = memory; }

        protected override void AddCore(scoped in SqlArguments arguments)
        {
            if (arguments[0].IsNull) { return; }
            string value = (string)arguments[0].ToObject()!;
            string? delimiter = arguments.Count > 1 ? (string?)arguments[1].ToObject() : null;
            SqlBuiltinScalarFunction.CheckLength((long)(_text?.Length ?? 0) + value.Length + (_text is not null ? delimiter?.Length ?? 0 : 0));
            int length = _text?.Length ?? 0, capacity = _text?.Capacity ?? 0;
            if (_text is null) { Reserve(104); capacity = 16; }
            else { AdmitAppend(delimiter?.Length ?? 0); }
            AdmitAppend(value.Length);
            if (_text is null) { _text = new StringBuilder(); }
            else { _text.Append(delimiter); }
            _text.Append(value);

            void AdmitAppend(int count)
            {
                int available = capacity - length;
                if (count > available)
                {
                    // ExpandByABlock keeps the old chunk plus a builder node and char array.
                    int size = Math.Max(count - available, Math.Min(capacity, 8000));
                    Reserve(48L + ((24L + 2L * size + 7) & ~7L));
                    capacity += size;
                }
                length += count;
            }
        }

        protected override SqlValue FinishCore() => SqlValue.FromObject(_text?.ToString());

        private void Reserve(long bytes) { _memory.Reserve(bytes); _bytes += bytes; }
        internal void ReleaseWindowState() { _memory.Release(_bytes); _bytes = 0; _text = null; }

        private sealed class DebugView
        {
            public DebugView(WindowAccumulator value) { _ = value; }
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlStringAggregateFunction _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStringAggregateFunction value)
        {
            _target = value;
        }

        public string Name => _target.Name;
        public global::Assimalign.Cohesion.Database.Sql.SqlFunctionKind Kind => _target.Kind;
        public global::Assimalign.Cohesion.Database.Sql.SqlType? VariadicParameter => _target.VariadicParameter;
        public global::Assimalign.Cohesion.Database.Sql.SqlType ReturnType => _target.ReturnType;
        public global::Assimalign.Cohesion.Database.Sql.SqlFunctionVolatility Volatility => _target.Volatility;
        public global::Assimalign.Cohesion.Database.Sql.SqlNullBehavior NullBehavior => _target.NullBehavior;
        public bool IsNeverNull => _target.IsNeverNull;
    }
}
