using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// <c>MIN(value)</c> and <c>MAX(value)</c>: a group's least or greatest non-NULL value, in the
/// order grouping and sorting use (<see cref="SqlValueComparer"/>), text under the collation the
/// call's context carries. The parameter and result are <see cref="SqlType.AnyElement"/>; a group
/// with no non-NULL value returns NULL.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlExtremumFunction {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlExtremumFunction.DebugView))]
internal sealed class SqlExtremumFunction : SqlAggregateFunction
{
    private readonly bool _maximum;

    /// <summary>Initializes one of the two functions.</summary>
    /// <param name="maximum"><see langword="true"/> for <c>MAX</c>; <see langword="false"/> for <c>MIN</c>.</param>
    internal SqlExtremumFunction(bool maximum)
        : base(maximum ? "MAX" : "MIN", [SqlType.AnyElement], SqlType.AnyElement)
    {
        _maximum = maximum;
        Usage = maximum ? "MAX(value)" : "MIN(value)";
    }

    /// <inheritdoc />
    protected override SqlAggregateAccumulator CreateAccumulatorCore(scoped in SqlFunctionContext context)
        => new Accumulator(context.Collation);

    /// <summary>One group's extreme value.</summary>
    [global::System.Diagnostics.DebuggerDisplay("Accumulator")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlExtremumFunction.Accumulator.DebugView))]
    internal sealed class Accumulator : SqlAggregateAccumulator
    {
        private readonly Collation _collation;
        private SqlValue _value;
        internal SqlValue Value => _value;

        internal Accumulator(Collation collation)
        {
            _collation = collation;
        }

        internal bool Replaces(in SqlValue value)
        {
            if (_value.IsNull) { return true; }
            int order = SqlValue.Compare(value, _value, _collation);
            return ((SqlExtremumFunction)Function)._maximum ? order > 0 : order < 0;
        }

        /// <inheritdoc />
        /// <exception cref="SqlEvaluationException">The row count overflowed (<c>CS02002</c>).</exception>
        protected override void AddCore(scoped in SqlArguments arguments) => AddStored(arguments[0]);

        internal bool CanCompareBytes => _value.Type == DatabaseType.Binary ||
            _collation == Collation.Binary && (_value.Type == DatabaseType.Character ||
                _value.Type == DatabaseType.String && _value.ToObject() is string);

        internal bool ReplacesBytes(ReadOnlySpan<byte> bytes)
        {
            if (_value.Type == DatabaseType.Binary)
            {
                int order = bytes.SequenceCompareTo(_value.AsBinary().Span);
                return ((SqlExtremumFunction)Function)._maximum ? order > 0 : order < 0;
            }
            // Binary compares scalar values. Compare bounded UTF-8 runs of the
            // winner so an arbitrarily long stored value needs no string scratch.
            var text = _value.AsString().AsSpan();
            if (_value.Type == DatabaseType.Character)
            {
                text = text.TrimEnd(' ');
                bytes = bytes.TrimEnd((byte)' ');
            }
            Span<byte> buffer = stackalloc byte[256];
            while (!text.IsEmpty)
            {
                System.Text.Unicode.Utf8.FromUtf16(text, buffer, out int read, out int written);
                int length = Math.Min(written, bytes.Length);
                int order = bytes[..length].SequenceCompareTo(buffer[..length]);
                if (order == 0 && written > length) { order = -1; }
                if (order != 0) { return (order > 0) == ((SqlExtremumFunction)Function)._maximum; }
                bytes = bytes[length..];
                text = text[read..];
            }
            return !bytes.IsEmpty && ((SqlExtremumFunction)Function)._maximum;
        }

        internal void CountInput()
        {
            try
            {
                CountRow();
            }
            catch (OverflowException exception)
            {
                throw SqlEvaluationException.NumericValueOutOfRange(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.AccumulatorAddCoreSqlEvaluation2, Function.Name), exception);
            }
        }

        internal void AddStored(in SqlValue value)
        {
            CountInput();
            if (Replaces(value))
            {
                _value = value;
            }
        }

        /// <inheritdoc />
        protected override SqlValue FinishCore() => Value;

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlExtremumFunction.Accumulator value)
            {
                _ = value;
            }
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlExtremumFunction _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlExtremumFunction value)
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
