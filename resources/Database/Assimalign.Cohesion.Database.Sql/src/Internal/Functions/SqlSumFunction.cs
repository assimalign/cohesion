using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// <c>SUM(numeric)</c> and <c>AVG(numeric)</c>: the sum, or the mean, of a group's non-NULL values,
/// accumulated in DECIMAL with checked arithmetic. An overflow fails the statement as
/// <c>CS02002</c>; a group with no non-NULL value returns NULL. The parameter is the numeric
/// pseudo-type, so a call over text fails while planning (<c>CS01006</c>); a non-number that only
/// a row reveals fails when it is added.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlSumFunction {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlSumFunction.DebugView))]
internal sealed class SqlSumFunction : SqlAggregateFunction
{
    private readonly bool _average;

    /// <summary>Initializes one of the two functions.</summary>
    /// <param name="average"><see langword="true"/> for <c>AVG</c>; <see langword="false"/> for <c>SUM</c>.</param>
    internal SqlSumFunction(bool average)
        : base(average ? "AVG" : "SUM", [SqlType.AnyNumeric], SqlType.Numeric)
    {
        _average = average;
        Usage = average ? "AVG(numeric)" : "SUM(numeric)";
    }

    /// <inheritdoc />
    protected override SqlAggregateAccumulator CreateAccumulatorCore(scoped in SqlFunctionContext context)
        => new Accumulator(Name, _average);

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
                    DatabaseType.Float32 => Convert.ToDecimal(value.AsSingle()),
                    DatabaseType.Float64 => Convert.ToDecimal(value.AsDouble()),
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
