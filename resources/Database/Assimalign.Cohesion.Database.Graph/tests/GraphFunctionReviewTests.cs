using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphFunctionReviewTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Callback entity properties preserve cyclic, deep and large values and refuse a nested geometry")]
    [InlineData("node")]
    [InlineData("relationship")]
    [InlineData("path")]
    public void Invoke_NestedEntityProperty_ShouldValidateResultBeforeReturning(string shape)
    {
        var properties = new Dictionary<string, object?>();
        var node = new GraphNode(new GraphNodeId(1), ["Item"], properties);
        var edge = new GraphRelationship(new GraphRelationshipId(1), "R", node.Id, node.Id, properties);
        object entity = shape switch
        {
            "node" => node,
            "relationship" => edge,
            _ => new GraphPath([node, node], [edge])
        };
        var function = GraphScalarFunction.Create<object>("entity_result", () => entity);

        var leaf = new Dictionary<string, object?> { ["value"] = 17L };
        var wide = new object?[GraphValueCodec.MaxValueCount + 1];
        wide[^1] = leaf;
        object deep = wide;
        for (int i = 0; i <= GraphValueCodec.MaxDepth; i++) { deep = new object?[] { deep }; }
        var children = new object?[] { properties, deep };
        properties["p"] = children;
        properties["alias"] = children;

        function.Invoke(new GraphArguments([])).ShouldBeSameAs(entity);
        var geometry = DatabaseGeometry.Parse("POINT EMPTY");
        leaf["value"] = geometry;
        Should.Throw<DatabaseException>(() => function.Invoke(new GraphArguments([])))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05021");

        properties.Count.ShouldBe(2);
        properties["p"].ShouldBeSameAs(children);
        properties["alias"].ShouldBeSameAs(children);
        children[0].ShouldBeSameAs(properties);
        children[1].ShouldBeSameAs(deep);
        wide[^1].ShouldBeSameAs(leaf);
        leaf["value"].ShouldBeSameAs(geometry);
        var array = new int?[] { 1, null };
        leaf["value"] = array;
        function.Invoke(new GraphArguments([])).ShouldBeSameAs(entity);
        leaf["value"].ShouldBeSameAs(array);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Functions: application timeout and I/O receive callback diagnostics")]
    [InlineData("timeout")]
    [InlineData("io")]
    [InlineData("file")]
    public async Task ExecuteAsync_CallbackFailure_ShouldKeepCauseAndMessageAsync(string kind)
    {
        // Arrange
        Exception cause = kind switch { "timeout" => new TimeoutException("callback timeout"), "io" => new IOException("callback IO"), _ => new FileNotFoundException("callback file") };
        var builder = GraphDatabaseEngine.CreateBuilder("errors");
        builder.Functions.Add(GraphScalarFunction.Create<long>("fail", () => throw cause));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => Rows(session, "RETURN fail()"));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05021");
        failure.InnerException.ShouldBeSameAs(cause);
        failure.Message.ShouldContain(cause.Message, Case.Sensitive);
        (await Rows(session, "RETURN 7")).ShouldBe(new object?[] { 7L });
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Functions: nonfinite scalar aggregate and nested results violate the result contract")]
    [InlineData("nan()")]
    [InlineData("infinite(1)")]
    [InlineData("nested_nan()")]
    public async Task ExecuteAsync_NonfiniteResult_ShouldFailContractAsync(string expression)
    {
        // Arrange
        var builder = GraphDatabaseEngine.CreateBuilder("finite");
        builder.Functions.Add(GraphScalarFunction.Create<double>("nan", () => double.NaN));
        builder.Functions.Add(GraphScalarFunction.Create<object>("nested_nan", () => new object?[] { new object?[] { double.NaN } }));
        builder.Functions.Add(GraphAggregateFunction.Create<long, long, double>("infinite", () => 0L, (state, value) => state + value, _ => double.PositiveInfinity, _ => 8));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => Rows(session, "RETURN " + expression));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05021");
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Functions: volatile aggregate inputs execute once per row and appearance")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_VolatileAggregateArgument_ShouldEvaluateEachAppearanceAsync(bool native)
    {
        // Arrange
        int calls = 0;
        var builder = GraphDatabaseEngine.CreateBuilder("volatile");
        builder.Functions.Add(GraphScalarFunction.Create<long, long>("tick", _ => ++calls));
        builder.Functions.Add(GraphAggregateFunction.Create<long, long, long>("total", () => 0L, (state, value) => state + value, state => state, _ => 8));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        string aggregate = native ? "sum" : "total";
        var values = await Rows(session, $"FOR v IN [1,2] RETURN {aggregate}(tick(v)) AS first, {aggregate}(tick(v)) AS second");

        // Assert
        calls.ShouldBe(4);
        values.ShouldBe(new object?[] { 4L, 6L });
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Functions: Any accepts nested query lists")]
    public async Task ExecuteAsync_AnyNestedList_ShouldRetainValueAsync()
    {
        // Arrange
        var builder = GraphDatabaseEngine.CreateBuilder("any");
        builder.Functions.Add(GraphScalarFunction.Create<object, object>("echo_any", value => value));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var values = await Rows(session, "RETURN echo_any([[1]])[0]");

        // Assert
        values.ShouldHaveSingleItem().ShouldBeOfType<object[]>().ShouldBe(new object?[] { 1L });
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Functions: unsupported numeric CLR adapters are refused at creation")]
    public void Create_NoncanonicalNumericTypes_ShouldRefuseBeforeRegistration()
    {
        // Arrange / Act / Assert
        Should.Throw<ArgumentException>(() => GraphScalarFunction.Create<int, int>("f", value => value));
        Should.Throw<ArgumentException>(() => GraphScalarFunction.Create<short, short>("f", value => value));
        Should.Throw<ArgumentException>(() => GraphScalarFunction.Create<sbyte, sbyte>("f", value => value));
        Should.Throw<ArgumentException>(() => GraphScalarFunction.Create<byte, byte>("f", value => value));
        Should.Throw<ArgumentException>(() => GraphScalarFunction.Create<ushort, ushort>("f", value => value));
        Should.Throw<ArgumentException>(() => GraphScalarFunction.Create<uint, uint>("f", value => value));
        Should.Throw<ArgumentException>(() => GraphScalarFunction.Create<ulong, ulong>("f", value => value));
        Should.Throw<ArgumentException>(() => GraphScalarFunction.Create<float, float>("f", value => value));
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Functions: called-on-NULL typed inputs must accept NULL at creation")]
    public void Create_NonnullableCalledOnNull_ShouldRefuse()
    {
        // Arrange / Act / Assert
        Should.Throw<ArgumentException>(() => GraphScalarFunction.Create<long, long>("f", value => value, GraphNullBehavior.CalledOnNullInput));
        Should.Throw<ArgumentException>(() => GraphScalarFunction.Create<long?, long, long>("f", (a, b) => b, GraphNullBehavior.CalledOnNullInput));
        Should.Throw<ArgumentException>(() => GraphAggregateFunction.Create<long, long, long>("f", () => 0L, (a, b) => a + b, a => a, _ => 8, GraphNullBehavior.CalledOnNullInput));
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Functions: dynamic argument mismatch uses a value diagnostic before callback")]
    public async Task ExecuteAsync_ArgumentMismatch_ShouldUseValueCodeAsync()
    {
        // Arrange
        int calls = 0;
        var builder = GraphDatabaseEngine.CreateBuilder("argument");
        builder.Functions.Add(GraphScalarFunction.Create<long, long>("integer_only", value => { calls++; return value; }));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        await session.ExecuteAsync("INSERT (:Input {value:1.5})", cancellationToken: CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => Rows(session, "MATCH (n:Input) RETURN integer_only(n.value)"));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG02013");
        calls.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Functions: adapter conversions fail with a value code before scalar or aggregate delegates run")]
    [InlineData(false)]
    [InlineData(true)]
    public void Invoke_TypedArrayConversion_ShouldUseValueCodeBeforeDelegate(bool aggregate)
    {
        // Arrange
        int calls = 0;
        GraphFunction function = aggregate
            ? GraphAggregateFunction.Create<long, object[], long>("array_input", () => 0L, (total, _) => { calls++; return total; }, total => total, _ => 8)
            : GraphScalarFunction.Create<object[], long>("array_input", _ => ++calls);

        // Act
        var failure = Should.Throw<DatabaseException>(() => InvokeArray(function));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG02013");
        failure.InnerException.ShouldBeOfType<InvalidCastException>();
        calls.ShouldBe(0);

        var bodyFailure = new InvalidCastException("application cast failed");
        GraphFunction failingBody = aggregate
            ? GraphAggregateFunction.Create<long, object[], long>("array_body", () => 0L, (_, _) => throw bodyFailure, total => total, _ => 8)
            : GraphScalarFunction.Create<object[], long>("array_body", _ => throw bodyFailure);
        var callbackFailure = Should.Throw<DatabaseException>(() => InvokeArray(failingBody, valid: true));
        callbackFailure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05021");
        callbackFailure.InnerException.ShouldBeSameAs(bodyFailure);
    }

    private static void InvokeArray(GraphFunction function, bool valid = false)
    {
        // A query list is a valid shape, but List<object> cannot be read as the typed object[] parameter.
        object value = valid ? new object?[] { 1L } : new List<object?> { 1L };
        var arguments = new GraphArguments(new object?[] { value });
        if (function is GraphScalarFunction scalar) { scalar.Invoke(in arguments); return; }
        GraphFunctionContext context = default;
        using var state = ((GraphAggregateFunction)function).CreateAccumulator(in context);
        state.Add(in arguments);
    }

    private static async Task<object?[]> Rows(GraphDatabaseSession session, string text)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(text, cancellationToken: CancellationToken.None);
        var values = new List<object?>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        { values.AddRange(Enumerable.Range(0, result.Columns.Count).Select(row.GetValue)); }
        return values.ToArray();
    }
}
