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
            DatabaseType.Float32 => new FloatingAccumulator<float>(_average),
            DatabaseType.Float64 => new FloatingAccumulator<double>(_average),
            _ => new Accumulator(Name, _average),
        };

    [System.Diagnostics.DebuggerDisplay("FloatingAccumulator")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(FloatingAccumulator<>.DebugView))]
    private sealed class FloatingAccumulator<T> : SqlAggregateAccumulator where T : struct, IFloatingPointIeee754<T>
    {
        private readonly bool _average;
        private long _count;
        private T _sum;

        internal FloatingAccumulator(bool average)
        {
            _average = average;
        }

        protected override void AddCore(scoped in SqlArguments arguments)
        {
            var value = arguments[0];
            T number = value.Type == DatabaseType.Float32 ? T.CreateChecked(value.AsSingle()) : T.CreateChecked(value.AsDouble());
            // The first input supplies the sign of zero for SUM. AVG starts with a zero double sum.
            T next = _count == 0 && !_average ? number : _sum + number;
            if (T.IsInfinity(next) && T.IsFinite(_sum) && T.IsFinite(number))
            {
                throw SqlEvaluationException.NumericValueOutOfRange(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    ErrorMessages.FloatingAggregateOverflow, _average ? "AVG" : "SUM", SqlValueConverter<T>.Type.Name));
            }
            _sum = next;
            _count = checked(_count + 1);
        }

        protected override SqlValue FinishCore()
            => _count == 0 ? SqlValue.Null : SqlValueConverter<T>.ToValue(_average ? _sum / T.CreateChecked(_count) : _sum);

        private sealed class DebugView
        {
            public DebugView(FloatingAccumulator<T> value) { _ = value; }
        }
    }

    /// <summary>One group's count and decimal sum.</summary>
    [global::System.Diagnostics.DebuggerDisplay("Accumulator")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlSumFunction.Accumulator.DebugView))]
    private sealed class Accumulator : SqlAggregateAccumulator
    {
        private readonly string _name;
        private readonly bool _average;
        private long _count;
        private decimal _sum;

        internal Accumulator(string name, bool average)
        {
            _name = name;
            _average = average;
        }

        /// <inheritdoc />
        /// <exception cref="SqlEvaluationException">The sum or the count overflowed (<c>CS02002</c>).</exception>
        /// <exception cref="DatabaseException">The value is not a number.</exception>
        protected override void AddCore(scoped in SqlArguments arguments)
        {
            var value = arguments[0];
            try
            {
                _count = checked(_count + 1);
                decimal number = value.Type switch
                {
                    DatabaseType.Int8 => value.AsSByte(),
                    DatabaseType.Int16 => value.AsInt16(),
                    DatabaseType.Int32 => value.AsInt32(),
                    DatabaseType.Int64 => value.AsInt64(),
                    DatabaseType.Decimal => value.AsDecimal(),
                    _ => throw DatabaseException.CreateEngineFailure(SqlExecutionException.DatatypeMismatchCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.AccumulatorAddCoreDatabase, _name)),
                };
                _sum = checked(_sum + number);
            }
            catch (OverflowException exception)
            {
                throw SqlEvaluationException.NumericValueOutOfRange(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.AccumulatorAddCoreSqlEvaluation2, _name), exception);
            }
        }

        /// <summary>Decimal division keeps a fractional mean, rounding to even at the last digit.</summary>
        /// <returns>The sum or the mean; NULL for a group without a non-NULL value.</returns>
        protected override SqlValue FinishCore()
            => _count == 0 ? SqlValue.Null : SqlValue.FromDecimal(_average ? _sum / _count : _sum);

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
