using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Client.Tests;

/// <summary>
/// Label expressions and predicates have no fixed length or nesting limit (#1139 follow-up, owner
/// decision 2026-10-02: "do what Neo4j does"), through the production GraphDatabaseServer and
/// Graph.Client over Connections.InMemory: 10,000-name chains in MATCH, WHERE and INSERT return the
/// expected rows, and a statement nested deeper than the server thread's stack is a CG05008
/// execution failure that keeps the pooled session, where Neo4j reports its transient
/// StackOverFlowError and keeps the connection. An insertion past the 16 MiB an element may take is
/// a CG02009 execution failure that keeps the session the same way.
/// </summary>
public sealed class GraphLabelChainWireTests
{
    private const int chainLength = 10_000;

    private static readonly string[] _labels = Enumerable.Range(0, 100).Select(i => "L" + i.ToString(CultureInfo.InvariantCulture)).ToArray();
    private static readonly string[] _types = Enumerable.Range(0, 10).Select(i => "T" + i.ToString(CultureInfo.InvariantCulture)).ToArray();

    [Fact(DisplayName = "Cohesion Test [Graph.Client] - Label chains: 10,000-name chains in MATCH, WHERE and INSERT return the expected rows")]
    public async Task QueryAsync_TenThousandNameChains_ShouldReturnExpectedRows()
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.ExecuteAsync("INSERT (:" + string.Join("&", _labels) + " {name: 'all'}), (:L0 {name: 'one'}), (:X {name: 'x'})",
            cancellationToken: harness.Token);
        await connection.ExecuteAsync("MATCH (a), (b) WHERE a.name = 'all' AND b.name = 'one' INSERT " +
            string.Join(", ", _types.Select(type => "(a)-[:" + type + " {name: '" + type.ToLowerInvariant() + "'}]->(b)")),
            cancellationToken: harness.Token);

        // Act
        long colons = await connection.ExecuteAsync("INSERT (:" + Chain(":") + " {name: 'colons'})", cancellationToken: harness.Token);
        long ampersands = await connection.ExecuteAsync("INSERT (:" + Chain("&") + " {name: 'ampersands'})", cancellationToken: harness.Token);
        var any = await connection.QueryAsync("MATCH (n:" + Chain("|") + ") RETURN n.name AS name", cancellationToken: harness.Token);
        var every = await connection.QueryAsync("MATCH (n:" + Chain("&") + ") RETURN n.name", cancellationToken: harness.Token);
        var colonMatch = await connection.QueryAsync("MATCH (n:" + Chain(":") + ") RETURN n.name", cancellationToken: harness.Token);
        var labeledEvery = await connection.QueryAsync("MATCH (n) WHERE n IS LABELED " + Chain("&") + " RETURN n.name",
            cancellationToken: harness.Token);
        var labeled = await connection.QueryAsync("MATCH (n) WHERE n IS NOT LABELED " + Chain("|") + " RETURN n.name",
            cancellationToken: harness.Token);
        var predicates = await connection.QueryAsync("MATCH (n) WHERE " +
            string.Join(" AND ", Enumerable.Range(0, chainLength).Select(i => "n:" + _labels[i % _labels.Length])) + " RETURN n.name",
            cancellationToken: harness.Token);
        var edges = await connection.QueryAsync("MATCH (a)-[r:" + Chain(_types, "|") + "]->(b) RETURN r.name", cancellationToken: harness.Token);

        // Assert
        colons.ShouldBe(1);
        ampersands.ShouldBe(1);
        any.Columns.Select(column => column.Name).ShouldBe(["name"]);
        any.Select(row => (string?)row[0]).ShouldBe(["all", "one", "colons", "ampersands"], ignoreOrder: true);
        every.Select(row => (string?)row[0]).ShouldBe(["all", "colons", "ampersands"], ignoreOrder: true);
        colonMatch.Select(row => (string?)row[0]).ShouldBe(["all", "colons", "ampersands"], ignoreOrder: true);
        labeledEvery.Select(row => (string?)row[0]).ShouldBe(["all", "colons", "ampersands"], ignoreOrder: true);
        labeled.ShouldHaveSingleItem()[0].ShouldBe("x");
        predicates.Select(row => (string?)row[0]).ShouldBe(["all", "colons", "ampersands"], ignoreOrder: true);
        edges.Select(row => (string?)row[0]).ShouldBe(_types.Select(type => type.ToLowerInvariant()), ignoreOrder: true);
        connection.IsOpen.ShouldBeTrue();
    }

    /// <summary>
    /// Two properties of one request can pass the 16 MiB an element may take. The store refuses the
    /// element, the server reports the CG02009 execution failure, and the same pooled session
    /// serves the next query.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph.Client] - Element size: an element past 16 MiB is a CG02009 execution failure that keeps the session")]
    public async Task ExecuteAsync_OversizedElement_ShouldFailAndKeepSession()
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.ExecuteAsync("INSERT (:L0 {name: 'one'})", cancellationToken: harness.Token);
        Guid sessionId = harness.Server.Sessions.ShouldHaveSingleItem().Id;

        // Act
        var error = await Should.ThrowAsync<GraphClientException>(async () =>
            await connection.ExecuteAsync("INSERT (:L0 {a: $half, b: $half})",
                new Dictionary<string, object?> { ["half"] = new string('h', 8 * 1024 * 1024) }, harness.Token));

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        error.Diagnostics.ShouldContain(item => item.Code == "CG02009");
        error.Message.ShouldNotContain("CG02009:", Case.Sensitive);
        connection.IsOpen.ShouldBeTrue();
        (await connection.QueryAsync("MATCH (n) RETURN n.name", cancellationToken: harness.Token))
            .ShouldHaveSingleItem()[0].ShouldBe("one");
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(sessionId);
    }

    /// <summary>
    /// A node with 10,000 labels and a 1 MB property goes over the wire both ways.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph.Client] - Element size: 10,000 labels and a 1 MB property go in and come back")]
    public async Task ExecuteAsync_ManyLabelsAndLargeProperty_ShouldRoundTrip()
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        string text = string.Concat(Enumerable.Range(0, 125_000).Select(i => i.ToString("D7", CultureInfo.InvariantCulture) + ","));

        // Act
        await connection.ExecuteAsync("INSERT (:" + string.Join("&", Enumerable.Range(0, chainLength).Select(i => "Label" + i.ToString(CultureInfo.InvariantCulture))) + " {text: $text})",
            new Dictionary<string, object?> { ["text"] = text }, harness.Token);
        var rows = await connection.QueryAsync("MATCH (n:Label9999) RETURN n.text", cancellationToken: harness.Token);
        var labels = await connection.QueryAsync("SHOW LABELS", cancellationToken: harness.Token);

        // Assert
        rows.ShouldHaveSingleItem()[0].ShouldBe(text);
        labels.Count.ShouldBe(chainLength);
    }

    /// <summary>
    /// A 10,000-name INSERT disjunction cannot label a node: a coded execution failure, with a
    /// message cut to a readable length, that writes nothing and keeps the session.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph.Client] - Label chains: a 10,000-name INSERT disjunction is a CG05001 execution failure that keeps the session")]
    public async Task ExecuteAsync_TenThousandNameInsertDisjunction_ShouldFailAndKeepSession()
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.ExecuteAsync("INSERT (:L0 {name: 'one'})", cancellationToken: harness.Token);
        Guid sessionId = harness.Server.Sessions.ShouldHaveSingleItem().Id;

        // Act
        var error = await Should.ThrowAsync<GraphClientException>(async () =>
            await connection.ExecuteAsync("INSERT (:" + Chain("|") + ")", cancellationToken: harness.Token));

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        error.Diagnostics.ShouldContain(item => item.Code == "CG05001");
        error.Message.ShouldNotContain("CG05001:", Case.Sensitive);
        error.Message.Length.ShouldBeLessThan(1_000);
        connection.IsOpen.ShouldBeTrue();
        (await connection.QueryAsync("MATCH (n) RETURN n.name", cancellationToken: harness.Token))
            .ShouldHaveSingleItem()[0].ShouldBe("one");
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(sessionId);
    }

    /// <summary>
    /// The nested groups are deeper than any server thread's stack. The parse stops with
    /// CG00009, which the server reports as the CG05008 execution failure (the text is within the
    /// language; the thread is too small for it), and the same pooled session serves the next query.
    /// </summary>
    /// <remarks>
    /// The server parses on a thread pool thread, whose stack is 1.5 MB in this test project (see its
    /// project file). One level needs least once the JIT has optimized the parser: 177 bytes for
    /// <c>(</c> and <c>(L1|</c>, 214 for <c>!(</c> and 1,237 for the predicate, so at most 8,900
    /// levels fit. Each depth is 5 times that or more, and its tokens still fit in the server's parse
    /// memory limit, which refuses a longer text with CG05034 before the parse can nest.
    /// </remarks>
    /// <param name="template">The statement, with the nested text at <c>{0}</c>.</param>
    /// <param name="open">The text that opens one level.</param>
    /// <param name="leaf">The innermost text.</param>
    /// <param name="depth">The number of levels.</param>
    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Label chains: nesting past the server's stack is a CG05008 execution failure that keeps the session")]
    [InlineData("MATCH (n:{0}) RETURN n.name", "!(", "L0", 60_000)]
    [InlineData("MATCH (n) WHERE n:{0} RETURN n.name", "(L1|", "L0", 45_000)]
    [InlineData("MATCH (n) WHERE {0} RETURN n.name", "(n.name = 'one' AND ", "n.name = 'one'", 20_000)]
    [InlineData("INSERT (:{0})", "(", "L0", 60_000)]
    public async Task QueryAsync_NestingPastTheStack_ShouldFailAsCohdbg008AndKeepSession(string template, string open, string leaf, int depth)
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.ExecuteAsync("INSERT (:L0 {name: 'one'})", cancellationToken: harness.Token);
        Guid sessionId = harness.Server.Sessions.ShouldHaveSingleItem().Id;
        string gql = string.Format(CultureInfo.InvariantCulture, template,
            string.Concat(Enumerable.Repeat(open, depth)) + leaf + new string(')', depth));

        // Act
        var error = await Should.ThrowAsync<GraphClientException>(async () =>
            await connection.QueryAsync(gql, cancellationToken: harness.Token));

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        error.Diagnostics.ShouldContain(item => item.Code == "CG05008");
        error.Message.ShouldNotContain("CG05008:", Case.Sensitive);
        connection.IsOpen.ShouldBeTrue();
        (await connection.QueryAsync("MATCH (n:L0|%) RETURN n.name", cancellationToken: harness.Token))
            .ShouldHaveSingleItem()[0].ShouldBe("one");
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(sessionId);
    }

    private static string Chain(string separator) => Chain(_labels, separator);

    private static string Chain(string[] names, string separator)
        => string.Join(separator, Enumerable.Range(0, chainLength).Select(i => names[i % names.Length]));
}
