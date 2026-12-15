using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Xunit;
using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Client.Internal;
using Assimalign.Cohesion.Database.Protocol;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Client.Tests;

public sealed class GraphCompositeWireTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Client] - CLR arrays and lists return the same GQL lists locally and over the wire")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_ArrayParameters_ShouldMatchListsInProcessAndOnWire(bool tcp)
    {
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var session = await harness.Database.CreateSessionAsync(harness.Token);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);

        await Check(new[] { 1, 2, 3 });
        await Check(new[] { 1L, long.MaxValue });
        await Check(new[] { "a", "b" });
        await Check(new int?[] { 1, null, -2 });
        await Check(new[] { 1.5, -2.25 });
        await Check(new[] { true, false });
        await Check(Array.Empty<int>());
        await Compare(new int[][] { [1, 2], [], [3] }, new List<List<int>> { new() { 1, 2 }, new(), new() { 3 } });
        await Compare(new Dictionary<string, object?> { ["items"] = new[] { 1, 2 } },
            new Dictionary<string, object?> { ["items"] = new List<int> { 1, 2 } });

        Task Check<T>(T[] values) => Compare(values, values.ToList());

        async Task Compare(object array, object list)
        {
            const string query = "RETURN $a, $b";
            var parameters = new Dictionary<string, object?> { ["a"] = array, ["b"] = list };
            var request = GraphRequestEncoder.Create(query, parameters, compositeValues: true);
            request.Parameters["a"].ShouldBe(request.Parameters["b"]);
            await using var local = (DatabaseResultSet)await session.ExecuteAsync(query, parameters, harness.Token);
            int count = 0;
            await foreach (var row in local.GetRowsAsync(harness.Token))
            {
                count++;
                AssertValue(row.GetValue(0), list);
                AssertValue(row.GetValue(1), list);
            }
            count.ShouldBe(1);
            var wire = (await connection.QueryAsync(query, parameters, harness.Token)).ShouldHaveSingleItem();
            AssertValue(wire[0], list);
            AssertValue(wire[1], list);
        }

        static void AssertValue(object? actual, object? expected)
        {
            if (expected is IReadOnlyDictionary<string, object?> map)
            {
                var result = actual.ShouldBeAssignableTo<IReadOnlyDictionary<string, object?>>()!;
                result.Count.ShouldBe(map.Count);
                foreach (var pair in map) { AssertValue(result[pair.Key], pair.Value); }
            }
            else if (expected is IList list)
            {
                var items = actual.ShouldBeOfType<object?[]>();
                items.Length.ShouldBe(list.Count);
                for (int i = 0; i < items.Length; i++) { AssertValue(items[i], list[i]); }
            }
            else
            {
                actual?.GetType().ShouldBe(expected?.GetType());
                actual.ShouldBe(expected);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Composite parameters reject GUID elements locally and over the wire")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_GuidCompositeParameters_ShouldRejectGuidElements(bool tcp)
    {
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var session = await harness.Database.CreateSessionAsync(harness.Token);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        const string query = "RETURN $v";
        const string message = "A parameter requires a supported finite graph scalar value.";
        foreach (object list in new object[] { new[] { Guid.Empty }, new List<Guid> { Guid.Empty } })
        {
            await CheckRefusal(list);
            await CheckRefusal(new Dictionary<string, object?> { ["items"] = list });
        }
        foreach (object list in new object[] { Array.Empty<Guid>(), new List<Guid>() })
        {
            var parameters = new Dictionary<string, object?> { ["v"] = list };
            await using var local = (DatabaseResultSet)await session.ExecuteAsync(query, parameters, harness.Token);
            int count = 0;
            await foreach (var row in local.GetRowsAsync(harness.Token))
            {
                count++;
                row.GetValue(0).ShouldBeOfType<object?[]>().ShouldBeEmpty();
            }
            count.ShouldBe(1);
            var wire = (await connection.QueryAsync(query, parameters, harness.Token)).ShouldHaveSingleItem();
            wire[0].ShouldBeOfType<object?[]>().ShouldBeEmpty();
        }

        async Task CheckRefusal(object value)
        {
            var parameters = new Dictionary<string, object?> { ["v"] = value };
            var local = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query, parameters, harness.Token));
            var localDiagnostic = local.Diagnostics.ShouldHaveSingleItem();
            localDiagnostic.Code.ShouldBe("CG03003");
            localDiagnostic.Message.ShouldBe(message);

            var wire = await Should.ThrowAsync<GraphClientException>(async () => await connection.QueryAsync(query, parameters, harness.Token));
            wire.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
            var wireDiagnostic = wire.Diagnostics.ShouldHaveSingleItem();
            wireDiagnostic.Code.ShouldBe("CG03003");
            wireDiagnostic.Message.ShouldBe(message);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Client] - A list parameter uses list framing and scalar element tags")]
    public void Create_ArrayParameter_ShouldWriteListBytes()
    {
        var parameters = new Dictionary<string, object?> { ["v"] = new int?[] { 21, null } };
        var request = GraphRequestEncoder.Create("RETURN $v", parameters, compositeValues: true);
        byte[] encoded = GraphProtocolExecuteMessage.Decode(request.Encode()).Parameters["v"];
        // The value 21 belongs to the integer payload. Only component tags identify scalar types.
        encoded.ShouldBe(new byte[]
        {
            1, 2, 0, 0, 0,
            0, 5, 0, 0, 0, (byte)Types.DatabaseType.Int32, 128, 0, 0, 21,
            0, 1, 0, 0, 0, (byte)Types.DatabaseType.Null,
        });
        Should.Throw<GraphClientException>(() => GraphRequestEncoder.Create("RETURN $v", parameters, compositeValues: false));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Client] - A SQL array scalar hidden inside a list fails statement admission")]
    public async Task Execute_NestedSqlArrayCell_ShouldRefuseEvenWhenUnused()
    {
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var transport = await harness.ConnectionFactory.ConnectAsync(harness.Listener.EndPoint, harness.Token);
        await using var channel = new ProtocolChannel(transport.AsStream(), GraphProtocol.Family, true);
        await Send(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, "graph", "tester")
            { Capabilities = [GraphProtocol.CompositeValues.Name] }.Encode());
        (await Read()).Type.ShouldBe(ProtocolMessageType.Authenticate);
        await Send(ProtocolMessageType.AuthenticateResponse, ReadOnlyMemory<byte>.Empty);
        channel.SetAgreement(ProtocolReadyMessage.Decode((await Read()).Payload.Span));

        byte[] cell = Types.DatabaseValueCodec.EncodeComponent(new int[] { 1 });
        byte[] raw = [1, 1, 0, 0, 0, 0, (byte)cell.Length, 0, 0, 0, .. cell];
        await Send((ProtocolMessageType)GraphProtocolMessageType.Execute,
            new GraphProtocolExecuteMessage("RETURN 1", new Dictionary<string, byte[]> { ["p"] = raw }).Encode());
        var error = ProtocolErrorMessage.Decode((await Read()).Payload.Span);
        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        error.Message.ShouldContain("CG03003", Case.Sensitive);

        async Task Send(ProtocolMessageType type, ReadOnlyMemory<byte> payload)
        { await channel.Writer.WriteFrameAsync(new(type, payload), harness.Token); await channel.Writer.FlushAsync(harness.Token); }
        async Task<ProtocolFrame> Read() => (await channel.Reader.ReadFrameAsync(harness.Token)).ShouldNotBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Comprehensions: scalar entity-list projections cross Execute over both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_ComprehensionsAndSlices_ShouldPreserveScalarAdmissionAsync(bool tcp)
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.ExecuteAsync("INSERT (:N {k:1})-[:T {w:2}]->(:N {k:2})-[:T {w:3}]->(:N {k:3})", cancellationToken: harness.Token);
        Guid session = harness.Server.Sessions.ShouldHaveSingleItem().Id;
        // Act / Assert
        foreach (string source in new[]
        {
            "MATCH (a:N {k:1})-[rs:T]->{2}(b) RETURN [r IN rs | r.w]",
            "MATCH p=(a:N {k:1})-[:T]->{2}(b) RETURN [r IN relationships(p) | r.w]",
            "MATCH (a:N {k:1})-[rs:T]->{2}(b) WITH [r IN rs | {w:r.w}] AS values RETURN [v IN values | v.w]",
            "MATCH (a:N {k:1})-[rs:T]->{2}(b) RETURN [r IN rs[0..] | [r IN [r] | r.w][0]]",
        })
        {
            var row = (await connection.QueryAsync(source, cancellationToken: harness.Token)).ShouldHaveSingleItem();
            row[0].ShouldBeOfType<object?[]>().ShouldBe(new object?[] { 2L, 3L });
        }
        var nodes = (await connection.QueryAsync("MATCH p=(a:N {k:1})-[:T]->{2}(b) RETURN [n IN nodes(p)[1..] | n.k]", cancellationToken: harness.Token)).ShouldHaveSingleItem();
        nodes[0].ShouldBeOfType<object?[]>().ShouldBe(new object?[] { 2L, 3L });
        var parameters = new Dictionary<string, object?> { ["xs"] = new object?[] { 1L, null, 3L }, ["from"] = -2L };
        var values = (await connection.QueryAsync("RETURN [x IN $xs WHERE x IS NOT NULL | x*2], $xs[$from..], [x IN NULL | x], [1][..NULL]", parameters, harness.Token)).ShouldHaveSingleItem();
        values[0].ShouldBeOfType<object?[]>().ShouldBe(new object?[] { 2L, 6L });
        values[1].ShouldBeOfType<object?[]>().ShouldBe(new object?[] { null, 3L });
        values[2].ShouldBeNull(); values[3].ShouldBeNull();
        foreach (string expression in new[] { "[r IN rs | r]", "[r IN rs WHERE FALSE]", "rs[0..]", "[r IN rs | {r:r}]" })
        {
            var error = await Should.ThrowAsync<GraphClientException>(async () => await connection.QueryAsync(
                "MATCH (a:N {k:1})-[rs:T]->{2}(b) INSERT (:Unwritten) RETURN " + expression, cancellationToken: harness.Token));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05001");
        }
        var badBound = await Should.ThrowAsync<GraphClientException>(async () => await connection.QueryAsync("INSERT (:Unwritten) RETURN [1]['x'..]", cancellationToken: harness.Token));
        badBound.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG02014");
        foreach (var (query, code) in new[]
        {
            ("RETURN [1][..]", "CG00012"),
            ("EXPLAIN RETURN [1][1.5..]", "CG02014"),
            ("RETURN [x IN [] WHERE 1]", "CG02013"),
            ("EXPLAIN RETURN [x IN NULL WHERE 1]", "CG02013"),
            ("MERGE (n:Rejected {k:[x IN [1] | x]})", "CK00001"),
        })
        {
            var error = await Should.ThrowAsync<GraphClientException>(async () => await connection.QueryAsync(query, cancellationToken: harness.Token));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        }
        await connection.ExecuteAsync("UNWIND [1,2,1] AS k MERGE (n:CollectionMerge {k:[x IN [k] | x*2][0]}) ON CREATE SET n.c=[x IN [k] | x+10][0] ON MATCH SET n.m=[x IN [k] | x+20][0]", cancellationToken: harness.Token);
        var merged = await connection.QueryAsync("MATCH (n:CollectionMerge) RETURN n.k,n.c,n.m ORDER BY n.k", cancellationToken: harness.Token);
        merged.Count.ShouldBe(2);
        merged[0].ToArray().ShouldBe(new object?[] { 2L, 11L, 21L });
        merged[1].ToArray().ShouldBe(new object?[] { 4L, 12L, null });
        (await connection.QueryAsync("RETURN all(x IN [] WHERE TRUE)", cancellationToken: harness.Token)).ShouldHaveSingleItem()[0].ShouldBe(true);
        (await connection.QueryAsync("MATCH (n:Unwritten) RETURN count(*)", cancellationToken: harness.Token)).ShouldHaveSingleItem()[0].ShouldBe(0L);
        var explain = await connection.QueryAsync("EXPLAIN MATCH (a)-[rs]->{2}(b) RETURN [r IN rs | r.w]", cancellationToken: harness.Token);
        explain.ShouldNotBeEmpty();
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(session);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Composite values: malformed request parameters are protocol violations")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Execute_MalformedCompositeParameter_ShouldReportProtocolViolation(int form)
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var transport = await harness.ConnectionFactory.ConnectAsync(harness.Listener.EndPoint, harness.Token);
        await using var channel = new ProtocolChannel(transport.AsStream(), GraphProtocol.Family, true);
        await Send(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, "graph", "tester")
            { Capabilities = [GraphProtocol.CompositeValues.Name] }.Encode());
        (await Read()).Type.ShouldBe(ProtocolMessageType.Authenticate);
        await Send(ProtocolMessageType.AuthenticateResponse, ReadOnlyMemory<byte>.Empty);
        var ready = await Read(); channel.SetAgreement(ProtocolReadyMessage.Decode(ready.Payload.Span));
        byte[] component = form switch
        {
            0 => [255],
            1 => [1, 255, 255, 255, 127],
            _ => Enumerable.Repeat(new byte[] { 1, 1, 0, 0, 0 }, GraphValueCodec.MaxDepth + 1)
                .SelectMany(bytes => bytes).Concat(GraphValueCodec.Encode(null)).ToArray(),
        };
        // Act
        await Send((ProtocolMessageType)GraphProtocolMessageType.Execute,
            new GraphProtocolExecuteMessage("RETURN $p", new Dictionary<string, byte[]> { ["p"] = component }).Encode());
        // Assert
        var error = await Read(); error.Type.ShouldBe(ProtocolMessageType.Error);
        ProtocolErrorMessage.Decode(error.Payload.Span).Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);

        async Task Send(ProtocolMessageType type, ReadOnlyMemory<byte> payload)
        { await channel.Writer.WriteFrameAsync(new(type, payload), harness.Token); await channel.Writer.FlushAsync(harness.Token); }
        async Task<ProtocolFrame> Read() => (await channel.Reader.ReadFrameAsync(harness.Token)).ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Client] - Composite values: nested parameters and results round-trip on scalar and path exchanges")]
    public async Task Query_CompositeValues_ShouldRoundTripNestedRuntimeTypes()
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        object?[] values = [null, (sbyte)1, (short)2, 3, 4L, 0.1f, 0.1d, 0.1m, true, "name", (byte)1, (ushort)2, 3U, ulong.MaxValue];
        var parameters = new Dictionary<string, object?> { ["l"] = values, ["m"] = new Dictionary<string, object?> { ["items"] = values } };
        // Act
        var result = await connection.QueryAsync("RETURN $l, $m, [1,NULL,{k:[2]}]", parameters, harness.Token);
        // Assert
        var row = result.ShouldHaveSingleItem();
        var list = row[0].ShouldBeOfType<object?[]>();
        list.ShouldBe(values);
        list.Select(value => value?.GetType()).ShouldBe(values.Select(value => value?.GetType()));
        var map = row[1].ShouldBeAssignableTo<IReadOnlyDictionary<string, object?>>();
        map!["items"].ShouldBeOfType<object?[]>().ShouldBe(values);
        foreach (object? value in values.Skip(10))
        {
            var unsigned = (await connection.QueryAsync("INSERT (a:Unsigned {k:$p}) RETURN a.k",
                new Dictionary<string, object?> { ["p"] = value }, harness.Token)).ShouldHaveSingleItem()[0];
            unsigned.ShouldBe(value); unsigned?.GetType().ShouldBe(value?.GetType());
        }
        await connection.ExecuteAsync("INSERT (:P {k:1})", cancellationToken: harness.Token);
        int paths = 0;
        await foreach (var path in connection.QueryPathsAsync("MATCH (n:P) WHERE n.k IN $xs RETURN n",
            new Dictionary<string, object?> { ["xs"] = new List<long> { 1 } }, harness.Token)) { paths++; }
        paths.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Composite values: unnegotiated results fail before a header and reuse the session")]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task Execute_WithoutCapability_ShouldRejectBeforeHeader(ushort minor, bool tcp)
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var transport = await harness.ConnectionFactory.ConnectAsync(harness.Listener.EndPoint, harness.Token);
        await using var channel = new ProtocolChannel(transport.AsStream(), GraphProtocol.Family, true);
        await Send(ProtocolMessageType.Startup, new ProtocolStartupMessage(new(2, minor), "graph", "tester").Encode());
        (await Read()).Type.ShouldBe(ProtocolMessageType.Authenticate);
        await Send(ProtocolMessageType.AuthenticateResponse, ReadOnlyMemory<byte>.Empty);
        var ready = await Read();
        channel.SetAgreement(ProtocolReadyMessage.Decode(ready.Payload.Span));
        Guid session = harness.Server.Sessions.ShouldHaveSingleItem().Id;
        // Act
        foreach (string statement in new[] { "MATCH (a)-[r:T*0]->(b) RETURN r", "MATCH (a)-[r]->{1,3}(b) RETURN r", "MATCH ((x)->(y)){1,3} RETURN *", "MATCH (a)-[r]->{1,3}(b) WITH r RETURN r", "LET l = [1,2] RETURN l", "LET l = [[1]] FOR x IN l RETURN x", "LET l = [1] WITH l RETURN l", "RETURN [1] AS l NEXT RETURN l", "RETURN [1,NULL]", "RETURN NULL AS x UNION RETURN [1] AS x", "RETURN NULL AS x UNION ALL MATCH (n:Missing) RETURN [n] AS x", "RETURN {k:1}", "INSERT (:Unwritten) RETURN [1]", "INSERT (:Unwritten) RETURN {k:1}" })
        {
            await Execute(statement);
            var failure = await Read();
            // Assert
            failure.Type.ShouldBe(ProtocolMessageType.Error);
            var error = ProtocolErrorMessage.Decode(failure.Payload.Span);
            error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
            error.Message.ShouldContain("CG07016", Case.Sensitive);
        }
        var array = Types.DatabaseValueCodec.EncodeComponent(new int?[] { 1, null });
        await Send((ProtocolMessageType)GraphProtocolMessageType.Execute,
            new GraphProtocolExecuteMessage("RETURN $v", new Dictionary<string, byte[]> { ["v"] = array }).Encode());
        var arrayError = ProtocolErrorMessage.Decode((await Read()).Payload.Span);
        arrayError.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        arrayError.Message.ShouldContain("CG03003", Case.Sensitive);
        var vector = Types.DatabaseValueCodec.EncodeComponent(Types.DatabaseVector.Create([1f]));
        await Send((ProtocolMessageType)GraphProtocolMessageType.Execute,
            new GraphProtocolExecuteMessage("RETURN $v", new Dictionary<string, byte[]> { ["v"] = vector }).Encode());
        var vectorFailure = await Read();
        vectorFailure.Type.ShouldBe(ProtocolMessageType.Error);
        var vectorError = ProtocolErrorMessage.Decode(vectorFailure.Payload.Span);
        vectorError.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        vectorError.Message.ShouldContain("CG03003", Case.Sensitive);
        await Execute("MATCH (n:Unwritten) RETURN 1");
        (await Read()).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultHeader);
        (await Read()).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultComplete);
        await Execute("SHOW LABELS");
        (await Read()).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultHeader);
        (await Read()).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultComplete);
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(session);
        await Execute("RETURN 42");
        (await Read()).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultHeader);
        var scalar = await Read();
        scalar.Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultRow);
        scalar.Payload.ToArray().ShouldBe(Assimalign.Cohesion.Database.Types.DatabaseValueCodec.EncodeComponent(42L));
        (await Read()).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultComplete);

        async Task Send(ProtocolMessageType type, ReadOnlyMemory<byte> payload)
        { await channel.Writer.WriteFrameAsync(new(type, payload), harness.Token); await channel.Writer.FlushAsync(harness.Token); }
        async Task<ProtocolFrame> Read() => (await channel.Reader.ReadFrameAsync(harness.Token)).ShouldNotBeNull();
        Task Execute(string statement) => Send((ProtocolMessageType)GraphProtocolMessageType.Execute,
            new GraphProtocolExecuteMessage(statement, new Dictionary<string, byte[]>()).Encode());
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Values: entity member and subscript reads pass the Execute gate")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_EntityPropertyExpressions_ShouldReturnScalarProperties(bool tcp)
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.ExecuteAsync("INSERT (:Person {name:'Alice'}), (:Person {name:'Bob'})", cancellationToken: harness.Token);
        // Act / Assert
        var rows = await connection.QueryAsync("MATCH (a:Person) OPTIONAL MATCH (a)->(b) RETURN (a).name, COALESCE(b,a).name, a['name']", cancellationToken: harness.Token);
        rows.Select(row => row[0]).ShouldBe(new object?[] { "Alice", "Bob" }, ignoreOrder: true);
        foreach (var row in rows) { row[1].ShouldBe(row[0]); row[2].ShouldBe(row[0]); }
        await connection.ExecuteAsync("INSERT (:P)-[:T {name:'edge'}]->(:P)", cancellationToken: harness.Token);
        var edge = (await connection.QueryAsync("MATCH (a)-[r:T]->(b) RETURN (r).name, r['name']", cancellationToken: harness.Token)).ShouldHaveSingleItem();
        edge[0].ShouldBe("edge"); edge[1].ShouldBe("edge");
        var conditional = await connection.QueryAsync("RETURN 42, CASE 1 WHEN 1 THEN 2 ELSE [3] END, {k:1}, 4", cancellationToken: harness.Token);
        var mixed = conditional.ShouldHaveSingleItem();
        mixed[0].ShouldBe(42L); mixed[1].ShouldBe(2L); mixed[2].ShouldBeAssignableTo<IReadOnlyDictionary<string, object?>>(); mixed[3].ShouldBe(4L);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Composite values: constructed bounds roll back writes and retain the session")]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task Execute_ConstructedBound_ShouldRollBackAndReuse(bool tcp, int form)
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        Guid session = harness.Server.Sessions.ShouldHaveSingleItem().Id;
        string value = form == 0 ? new string('[', 65) + "1" + new string(']', 65) : "[$p,$p]";
        var parameters = new Dictionary<string, object?>();
        if (form != 0) { parameters["p"] = form == 1 ? new object?[40_000] : new string('a', 9 * 1024 * 1024); }
        // Act
        var error = await Should.ThrowAsync<GraphClientException>(async () => await connection.QueryAsync(
            "INSERT (:Unwritten) RETURN " + value, parameters, harness.Token));
        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        error.Message.ShouldContain("CG02013", Case.Sensitive);
        (await connection.QueryAsync("MATCH (n:Unwritten) RETURN 1", cancellationToken: harness.Token)).ShouldBeEmpty();
        (await connection.QueryAsync("RETURN 42", cancellationToken: harness.Token)).ShouldHaveSingleItem()[0].ShouldBe(42L);
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(session);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Parser failures: incomplete lists and nested subscripts retain the session")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_InvalidNesting_ShouldFailAndReuse(bool tcp)
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        Guid session = harness.Server.Sessions.ShouldHaveSingleItem().Id;
        // Act / Assert
        foreach (string query in new[] { "RETURN [", "RETURN [[", "MATCH (a) WHERE a.x IN [", "RETURN {k:[" })
        {
            foreach (string suffix in new[] { "", " -- comment" })
            {
                var error = await Should.ThrowAsync<GraphClientException>(async () => await connection.QueryAsync(query + suffix, cancellationToken: harness.Token));
                error.Code.ShouldBe(ProtocolErrorCode.ParseFailure);
                error.Message.ShouldContain("CG00002", Case.Sensitive);
            }
        }
        // The server parses on a thread pool thread whose stack is 8 MB on Linux against 1 to 1.5 MB
        // on Windows, so the depth must defeat 8 MB (GraphLabelChainWireTests uses the same depth).
        const int depth = 500_000;
        var deep = "RETURN " + string.Concat(Enumerable.Repeat("0[", depth)) + "0" + new string(']', depth);
        var nesting = await Should.ThrowAsync<GraphClientException>(async () => await connection.QueryAsync(deep, cancellationToken: harness.Token));
        nesting.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        nesting.Message.ShouldContain("CG05008", Case.Sensitive);
        (await connection.QueryAsync("RETURN 42", cancellationToken: harness.Token)).ShouldHaveSingleItem()[0].ShouldBe(42L);
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(session);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Client] - Composite values: unnegotiated parameter rejection happens before exchange creation")]
    public void Create_WithoutCapability_ShouldRefuseCompositeParametersLocally()
    {
        // Arrange / Act / Assert
        foreach (object value in new object[] { new List<long> { 1 }, new Dictionary<string, object?> { ["k"] = 1 } })
        {
            var error = Should.Throw<GraphClientException>(() => GraphRequestEncoder.Create("RETURN $p", new Dictionary<string, object?> { ["p"] = value }));
            error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        }
    }
}
