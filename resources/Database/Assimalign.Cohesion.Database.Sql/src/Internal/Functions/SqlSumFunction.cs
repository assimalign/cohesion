using System;
using System.Numerics;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// SUM and AVG skip NULLs and return NULL for an empty group. Exact inputs use checked
/// Decimal arithmetic. Floating sums round at each addition in the result type, including
/// DOUBLE for both floating averages. A finite overflow fails the statement with CS02002.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlSumFunction {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlSumFunction.DebugView))]
internal sealed class SqlSumFunction : SqlAggregateFunction
{
    private readonly bool _average;

    internal SqlSumFunction(bool average, SqlType input)
        : base(average ? "AVG" : "SUM", [input], average && input == SqlType.Real ? SqlType.Double : input)
    {
        _average = average;
        Usage = average ? "AVG(numeric)" : "SUM(numeric)";
    }

    internal bool IsFloating => ReturnType.Storage.Type is DatabaseType.Float32 or DatabaseType.Float64;

    /// <inheritdoc />
    protected override SqlAggregateAccumulator CreateAccumulatorCore(scoped in SqlFunctionContext context)
        => ReturnType.Storage.Type switch
        {
            DatabaseType.Float32 => new FloatingAccumulator<float>(),
            DatabaseType.Float64 => new FloatingAccumulator<double>(),
            _ => new Accumulator(),
        };

    [System.Diagnostics.DebuggerDisplay("FloatingAccumulator")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(FloatingAccumulator<>.DebugView))]
    private sealed class FloatingAccumulator<T> : SqlAggregateAccumulator where T : struct, IFloatingPointIeee754<T>
    {
        private T _sum;

        private bool Average => ((SqlSumFunction)Function)._average;

        protected override void AddCore(scoped in SqlArguments arguments) => AddStored(arguments[0]);

        internal void AddStored(in SqlValue value)
        {
            T number = value.Type == DatabaseType.Float32 ? T.CreateChecked(value.AsSingle()) : T.CreateChecked(value.AsDouble());
            // The first input supplies the sign of zero for SUM. AVG starts with a zero double sum.
            T next = RowCount == 0 && !Average ? number : _sum + number;
            if (T.IsInfinity(next) && T.IsFinite(_sum) && T.IsFinite(number))
            {
                throw SqlEvaluationException.NumericValueOutOfRange(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    ErrorMessages.FloatingAggregateOverflow, Function.Name, SqlValueConverter<T>.Type.Name));
            }
            _sum = next;
            CountRow();
        }

        protected override SqlValue FinishCore()
            => RowCount == 0 ? SqlValue.Null : SqlValueConverter<T>.ToValue(Average ? _sum / T.CreateChecked(RowCount) : _sum);

        private sealed class DebugView
        {
            public DebugView(FloatingAccumulator<T> value) { _ = value; }
        }
    }

    // The three native states accept a plain stored number directly. Widening
    // an integer to NUMERIC and a REAL to DOUBLE is exact.
    internal static void AddStored(SqlAggregateAccumulator state, in SqlValue value)
    {
        if (state is Accumulator exact) { exact.AddStored(value); }
        else if (state is FloatingAccumulator<double> wide) { wide.AddStored(value); }
        else { ((FloatingAccumulator<float>)state).AddStored(value); }
    }

    // A direct decimal input can keep its running value in the ordered group
    // frame. Both it and the ordinary accumulator use the same arithmetic.
    internal decimal AddExact(decimal sum, decimal number)
    {
        try { return checked(sum + number); }
        catch (OverflowException exception) { throw Overflow(exception); }
    }

    internal decimal FinishExact(decimal sum, long count) => _average ? sum / count : sum;

    private SqlEvaluationException Overflow(OverflowException exception)
        => SqlEvaluationException.NumericValueOutOfRange(
            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.AccumulatorAddCoreSqlEvaluation2, Name), exception);

    /// <summary>One group's count and decimal sum.</summary>
    [global::System.Diagnostics.DebuggerDisplay("Accumulator")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlSumFunction.Accumulator.DebugView))]
    internal sealed class Accumulator : SqlAggregateAccumulator
    {
        private decimal _sum;

        private SqlSumFunction Sum => (SqlSumFunction)Function;

        /// <inheritdoc />
        /// <exception cref="SqlEvaluationException">The sum or the count overflowed (<c>CS02002</c>).</exception>
        /// <exception cref="DatabaseException">The value is not a number.</exception>
        protected override void AddCore(scoped in SqlArguments arguments) => AddStored(arguments[0]);

        internal void AddStored(in SqlValue value)
            => AddDecimal(Number(value));

        internal decimal Number(in SqlValue value)
            => value.Type switch
            {
                DatabaseType.Int8 => value.AsSByte(),
                DatabaseType.Int16 => value.AsInt16(),
                DatabaseType.Int32 => value.AsInt32(),
                DatabaseType.Int64 => value.AsInt64(),
                DatabaseType.Decimal => value.AsDecimal(),
                _ => throw DatabaseException.CreateEngineFailure(SqlExecutionException.DatatypeMismatchCode,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.AccumulatorAddCoreDatabase, Function.Name)),
            };

        internal void AddDecimal(decimal number)
        {
            try { CountRow(); }
            catch (OverflowException exception) { throw Sum.Overflow(exception); }
            _sum = Sum.AddExact(_sum, number);
        }

        /// <summary>Decimal division keeps a fractional mean, rounding to even at the last digit.</summary>
        /// <returns>The sum or the mean; NULL for a group without a non-NULL value.</returns>
        protected override SqlValue FinishCore()
            => RowCount == 0 ? SqlValue.Null : SqlValue.FromDecimal(Sum.FinishExact(_sum, RowCount));

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlSumFunction.Accumulator value)
            {
                _ = value;
            }
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlSumFunction _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlSumFunction value)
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
