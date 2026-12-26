using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphRequestMemoryTests
{
    private const ProtocolMessageType execute = (ProtocolMessageType)GraphProtocolMessageType.Execute;
    private const long limit = 256L * 1024 * 1024;

    private readonly ITestOutputHelper _output;

    public GraphRequestMemoryTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Request memory: values over the budget give a coded refusal, fail the transaction and leave the connection usable (#2317)")]
    [InlineData("numbers")]
    [InlineData("maps")]
    [InlineData("arrays")]
    public async Task ExecuteAsync_ValuesOverTheBudget_ShouldRefuseAndContinue(string shape)
    {
        // Arrange
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, 256 * 1024 * 1024, ExecuteAsync_ValuesOverTheBudget_ShouldRefuseAndContinue, shape);
            return;
        }
        byte[] value = shape switch
        {
            "numbers" => List(65_535, [3, 1]),
            "maps" => List(32_767, [2, 1, 0, 0, 0, 1, 0, 0, 0, (byte)'a', 3, 1]),
            _ => List(1_000, Component(new DateTimeOffset?[65_535])),
        };
        byte[] payload = TestWire.ParametersPayload("RETURN 1", TestWire.ParametersPerFrame(value.Length), value);
        await TestWire.RunAsync(async (channel, _, token) =>
        {
            await TestWire.SendAsync(channel, execute, GraphProtocolExecuteMessage.Create("BEGIN").Encode(), token);
            await TestWire.ReadThroughAsync(channel, ProtocolMessageType.Ready, token);

            // Act
            await TestWire.SendAsync(channel, execute, payload, token);
            var refusal = await TestWire.ReadThroughAsync(channel, ProtocolMessageType.Ready, token);
            await TestWire.SendAsync(channel, execute, GraphProtocolExecuteMessage.Create("ROLLBACK").Encode(), token);
            await TestWire.ReadThroughAsync(channel, ProtocolMessageType.Ready, token);
            await TestWire.SendAsync(channel, execute, GraphProtocolExecuteMessage.Create("RETURN 1").Encode(), token);
            var next = await TestWire.ReadThroughAsync(channel, ProtocolMessageType.Ready, token);

            // Assert
            refusal.Select(frame => frame.Type).ShouldBe([ProtocolMessageType.Diagnostics, ProtocolMessageType.Error, ProtocolMessageType.Ready]);
            var diagnostic = ProtocolDiagnosticsMessage.Decode(refusal[0].Payload.Span).Entries.ShouldHaveSingleItem();
            diagnostic.Code.ShouldBe("CG05020");
            diagnostic.Message.ShouldNotBeNull().ShouldContain("268435456");
            ProtocolErrorMessage.Decode(refusal[1].Payload.Span).Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
            ProtocolTransactionStatusMessage.Decode(refusal[2].Payload.Span).Status.ShouldBe(ProtocolTransactionStatus.Failed);
            next.ShouldContain(frame => frame.Type == (ProtocolMessageType)GraphProtocolMessageType.ResultComplete);
        });
    }

    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Request memory: the lists that just fit the budget still work (#2317)")]
    [InlineData(85, true)]
    [InlineData(86, false)]
    public async Task ExecuteAsync_ValuesAtTheBudget_ShouldDecode(int lists, bool fits)
    {
        // Arrange
        byte[] payload = TestWire.ParametersPayload("RETURN $p00000[65534]", lists, List(65_535, [3, 1]));
        (DatabaseRequestMemory.Measure(payload, GraphRequestMemory.Value) <= limit).ShouldBe(fits);
        await TestWire.RunAsync(async (channel, _, token) =>
        {
            // Act
            await TestWire.SendAsync(channel, execute, payload, token);
            var answer = await TestWire.ReadThroughAsync(channel, ProtocolMessageType.Ready, token);

            // Assert
            answer.Any(frame => frame.Type == (ProtocolMessageType)GraphProtocolMessageType.ResultRow).ShouldBe(fits);
            answer.Any(frame => frame.Type == ProtocolMessageType.Error).ShouldBe(!fits);
        });
    }

    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Request memory: a value never counts more than a statement charges for keeping it (#2317)")]
    public void Value_EveryKind_ShouldStayWithinTheRetainedCharge()
    {
        // Arrange
        object?[] scalars =
        [
            true, (sbyte)-1, (byte)1, (short)-1, (ushort)1, -1, 1u, -1L, 1ul, 1.5f, 1.5d, 123.45m, "", "text", new string('x', 1000),
            Array.Empty<byte>(), new byte[1000], new DateOnly(2026, 1, 2), new TimeOnly(1, 2, 3), new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), TimeSpan.FromMinutes(5), Guid.NewGuid(),
            DatabaseVector.Create([1f, 2f, 3f]), GraphPoint.Create(4326, 1, 2, null), GraphPoint.Create(4979, 1, 2, 3),
        ];
        object?[] nested = [null, scalars, new Dictionary<string, object?>(), new Dictionary<string, object?> { ["a"] = scalars, [new string('k', 1000)] = null }];

        foreach (object? value in scalars.Append(scalars).Append(nested))
        {
            // Act
            long measured = GraphRequestMemory.Value(Encode(value));

            // Assert: the statement charges a key's header as well.
            long charged = Charge(value, out int keys);
            measured.ShouldBeInRange(charged - 32L * keys - 8L * Leaves(value), charged, value?.GetType().Name);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Request memory: a value cut at any byte is measured without a fault (#2317)")]
    public void Value_TruncatedAnywhere_ShouldNotThrow()
    {
        // Arrange
        byte[] encoded = Encode(new object?[] { "text", 1, 123.45m, (byte)1, GraphPoint.Create(4326, 1, 2, null), DatabaseVector.Create([1f, 2f]),
            new Dictionary<string, object?> { ["key"] = new object?[] { null, 1L } } });
        long whole = GraphRequestMemory.Value(encoded);

        for (int length = 0; length < encoded.Length; length++)
        {
            // Act and assert
            GraphRequestMemory.Value(encoded.AsSpan(0, length)).ShouldBeInRange(0, whole);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Request memory: a value counts no further than the decoder reads (#2317)")]
    public void Value_RefusedByTheDecoder_ShouldStopCountingThere()
    {
        // Arrange
        byte[] tooMany = List(65_536, [3, 1]);
        byte[] tooShort = List(65_535, [3, 1])[..1000];
        byte[] tooDeep = [.. Enumerable.Range(0, 1000).SelectMany(_ => new byte[] { 1, 1, 0, 0, 0 }), 3, 1];

        // Act and assert: 65 levels of one list with one item each.
        GraphRequestMemory.Value(tooMany).ShouldBe(0);
        GraphRequestMemory.Value(tooShort).ShouldBe(0);
        GraphRequestMemory.Value(tooDeep).ShouldBe(65 * 48);
    }

    private static byte[] List(int count, ReadOnlySpan<byte> item)
    {
        byte[] list = new byte[5 + count * item.Length];
        list[0] = 1;
        BitConverter.TryWriteBytes(list.AsSpan(1), count);
        for (int i = 0; i < count; i++) { item.CopyTo(list.AsSpan(5 + i * item.Length)); }
        return list;
    }

    // Any component fits the envelope of a scalar.
    private static byte[] Component(object value)
    {
        byte[] encoded = DatabaseValueCodec.EncodeComponent(value);
        return [0, .. BitConverter.GetBytes(encoded.Length), .. encoded];
    }

    private static byte[] Encode(object? value)
        => Assimalign.Cohesion.Database.Graph.Protocol.Internal.GraphValueEncoding.Encode<GraphEncodingMessages>(value);

    private static long Charge(object? value, out int keys)
    {
        keys = 0;
        long bytes = 0;
        var pending = new Stack<object?>();
        pending.Push(value);
        while (pending.TryPop(out object? next))
        {
            if (next is null) { continue; }
            if (next is IReadOnlyDictionary<string, object?> map) { keys += map.Count; }
            bytes += GraphValueMemory.Shallow(next);
            GraphValueMemory.PushChildren(next, pending);
        }
        return bytes;
    }

    private static int Leaves(object? value) => value switch
    {
        IReadOnlyDictionary<string, object?> map => map.Values.Sum(Leaves),
        object?[] list => list.Sum(Leaves),
        _ => 1,
    };
}
