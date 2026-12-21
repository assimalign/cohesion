using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlFunctionExtensibilityTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - A declared NUMERIC result rounds before checking precision on both result paths")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invoke_NumericResultModifier_ShouldEnforceAssignmentBounds(bool slow)
    {
        await using var engine = await BuildAsync(functions => functions.Add(new BoundedNumber()));
        await using var session = await SessionAsync(engine);
        await ExecuteAsync(session, "CREATE FUNCTION bounded_sql(p NUMERIC) RETURNS NUMERIC(3,1) STRICT RETURN p");
        // Use the built-in leaf with a constrained declaration without changing the public ABS overloads.
        var type = SqlType.Decimal(3, 1);
        SqlScalarFunction[] functions =
        [
            new SqlBuiltinScalarFunction("ABS", [SqlType.Numeric], type),
            (SqlScalarFunction)session.Database.Definitions.Functions.Catalog.GetOverloads("bounded_number").ShouldHaveSingleItem(),
            (SqlScalarFunction)session.Database.Definitions.Functions.Catalog.GetOverloads("bounded_sql").ShouldHaveSingleItem(),
        ];
        foreach (var function in functions)
        {
            decimal Invoke(decimal number)
            {
                var value = SqlValue.FromDecimal(number);
                var arguments = new SqlArguments([value]);
                return (slow ? function.CheckResultSlow(value, in arguments) : function.Invoke(in arguments)).AsDecimal();
            }

            Invoke(99.9m).ShouldBe(99.9m);
            Invoke(12.35m).ShouldBe(12.4m);
            Should.Throw<DatabaseException>(() => Invoke(99.95m)).Diagnostics[0].Code.ShouldBe("CS02002");
            Should.Throw<DatabaseException>(() => Invoke(100m)).Diagnostics[0].Code.ShouldBe("CS02002");
            function.Invoke(new SqlArguments([SqlValue.Null])).IsNull.ShouldBeTrue();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Widening an integer result enforces declared NUMERIC precision")]
    public void Invoke_NumericResultWidening_ShouldRefuseIntegerOverflow()
    {
        var builtin = new SqlBuiltinScalarFunction("FLOOR", [SqlType.BigInt], SqlType.Decimal(3, 1));
        builtin.Invoke(new SqlArguments([SqlValue.FromInt64(99)])).AsDecimal().ShouldBe(99m);
        Should.Throw<DatabaseException>(() => builtin.Invoke(new SqlArguments([SqlValue.FromInt64(100)])))
            .Diagnostics[0].Code.ShouldBe("CS02002");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Application, aggregate and SQL results enforce NUMERIC bounds on constants and rows")]
    [InlineData("bounded_number")]
    [InlineData("bounded_sql")]
    [InlineData("bounded_last")]
    public async Task Execute_NumericResultModifier_ShouldRoundAndRefuseOverflow(string function)
    {
        await using var engine = await BuildAsync(functions => functions.Add(new BoundedNumber()).Add(new BoundedLast()));
        await using var session = await SessionAsync(engine);
        await ExecuteAsync(session, "CREATE FUNCTION bounded_sql(p NUMERIC) RETURNS NUMERIC(3,1) IMMUTABLE RETURN p");
        await ExecuteAsync(session, "CREATE TABLE t (v NUMERIC)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (42.1),(-12.35),(99.95)");
        foreach (string value in new[] { "42.1", "-12.35", "99.95" })
        {
            foreach (string sql in new[] { $"SELECT {function}({value})", $"SELECT {function}(v) FROM t WHERE v={value}" })
            {
                if (value == "99.95")
                {
                    var error = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql));
                    error.Diagnostics[0].Code.ShouldBe("CS02002");
                }
                else
                {
                    (await RowsAsync(session, sql)).ShouldHaveSingleItem().ShouldBe([value == "42.1" ? 42.1m : -12.4m]);
                }
            }
        }
    }

    private sealed class BoundedNumber : SqlScalarFunction
    {
        internal BoundedNumber()
            : base("bounded_number", [SqlType.Numeric], SqlType.Decimal(3, 1), SqlFunctionVolatility.Immutable) { }

        protected override SqlValue InvokeCore(scoped in SqlArguments arguments) => arguments[0];
    }

    private sealed class BoundedLast : SqlAggregateFunction
    {
        internal BoundedLast() : base("bounded_last", [SqlType.Numeric], SqlType.Decimal(3, 1)) { }

        protected override SqlAggregateAccumulator CreateAccumulatorCore(scoped in SqlFunctionContext context) => new Accumulator();

        private sealed class Accumulator : SqlAggregateAccumulator
        {
            private SqlValue _value;
            protected override void AddCore(scoped in SqlArguments arguments) => _value = arguments[0];
            protected override SqlValue FinishCore() => _value;
        }
    }
}
