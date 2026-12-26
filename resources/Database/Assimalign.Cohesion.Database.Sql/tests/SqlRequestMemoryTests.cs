using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlRequestMemoryTests
{
    private const ProtocolMessageType execute = (ProtocolMessageType)SqlProtocolMessageType.Execute;
    private const long limit = 64L * 1024 * 1024;

    private readonly ITestOutputHelper _output;

    public SqlRequestMemoryTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Request memory: values over the budget give a coded refusal and leave the connection and its transaction usable (#2317)")]
    [InlineData("empty cells")]
    [InlineData("small integers")]
    [InlineData("short texts")]
    [InlineData("many names")]
    public async Task ExecuteAsync_ValuesOverTheBudget_ShouldRefuseAndContinue(string shape)
    {
        // Arrange
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, 256 * 1024 * 1024, ExecuteAsync_ValuesOverTheBudget_ShouldRefuseAndContinue, shape);
            return;
        }
        byte[] value = DatabaseValueCodec.EncodeComponent(shape switch
        {
            "empty cells" => new DateTimeOffset?[65_535],
            "small integers" => new sbyte[65_535],
            "short texts" => Enumerable.Repeat("a", 65_535).ToArray(),
            _ => true,
        });
        byte[] payload = TestWire.ParametersPayload("SELECT 1", TestWire.ParametersPerFrame(value.Length), value);
        await TestWire.RunAsync(async (channel, _, token) =>
        {
            await TestWire.SendAsync(channel, execute, ProtocolExecuteMessage.Create("BEGIN").Encode(), token);
            await TestWire.ReadThroughAsync(channel, ProtocolMessageType.Ready, token);

            // Act
            await TestWire.SendAsync(channel, execute, payload, token);
            var refusal = await TestWire.ReadThroughAsync(channel, ProtocolMessageType.Ready, token);
            await TestWire.SendAsync(channel, execute, ProtocolExecuteMessage.Create("SELECT 1").Encode(), token);
            var next = await TestWire.ReadThroughAsync(channel, ProtocolMessageType.Ready, token);

            // Assert
            refusal.Select(frame => frame.Type).ShouldBe([ProtocolMessageType.Diagnostics, ProtocolMessageType.Error, ProtocolMessageType.Ready]);
            var diagnostic = ProtocolDiagnosticsMessage.Decode(refusal[0].Payload.Span).Entries.ShouldHaveSingleItem();
            diagnostic.Code.ShouldBe("CS05067");
            diagnostic.Message.ShouldNotBeNull().ShouldContain("67108864");
            ProtocolErrorMessage.Decode(refusal[1].Payload.Span).Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
            ProtocolTransactionStatusMessage.Decode(refusal[2].Payload.Span).Status.ShouldBe(ProtocolTransactionStatus.Active);
            next.ShouldContain(frame => frame.Type == (ProtocolMessageType)SqlProtocolMessageType.ResultComplete);
        });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Request memory: the values that just fit the budget still work (#2317)")]
    [InlineData("empty cells", 31, true)]
    [InlineData("empty cells", 32, false)]
    [InlineData("small integers", 30, true)]
    [InlineData("small integers", 31, false)]
    public async Task ExecuteAsync_ValuesAtTheBudget_ShouldDecode(string shape, int arrays, bool fits)
    {
        // Arrange
        byte[] value = DatabaseValueCodec.EncodeComponent(shape == "empty cells" ? new DateTimeOffset?[65_535] : new sbyte[65_535]);
        byte[] payload = TestWire.ParametersPayload("SELECT cardinality(@p00000)", arrays, value);
        (DatabaseRequestMemory.Measure(payload, SqlRequestMemory.Value) <= limit).ShouldBe(fits);
        await TestWire.RunAsync(async (channel, _, token) =>
        {
            // Act
            await TestWire.SendAsync(channel, execute, payload, token);
            var answer = await TestWire.ReadThroughAsync(channel, ProtocolMessageType.Ready, token);

            // Assert
            answer.Any(frame => frame.Type == (ProtocolMessageType)SqlProtocolMessageType.ResultRow).ShouldBe(fits);
            answer.Any(frame => frame.Type == ProtocolMessageType.Error).ShouldBe(!fits);
        });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Request memory: a text that fills the largest request still works (#2317)")]
    public async Task ExecuteAsync_TextOfTheLargestRequest_ShouldDecode()
    {
        // Arrange
        byte[] value = DatabaseValueCodec.EncodeComponent(new string('a', (int)ProtocolFrameHeader.MaxPayloadLength - 100));
        byte[] payload = TestWire.ParametersPayload("SELECT char_length(@p00000)", 1, value);
        await TestWire.RunAsync(async (channel, _, token) =>
        {
            // Act
            await TestWire.SendAsync(channel, execute, payload, token);
            var answer = await TestWire.ReadThroughAsync(channel, ProtocolMessageType.Ready, token);

            // Assert
            answer.ShouldContain(frame => frame.Type == (ProtocolMessageType)SqlProtocolMessageType.ResultRow);
        });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Request memory: the estimate of an array is what its decoded cells and the statement's copy take (#2317)")]
    [MemberData(nameof(Arrays))]
    public void Value_Array_ShouldMeasureItsCells(Array array, int cellBytes, int boxBytes)
    {
        // Arrange
        byte[] encoded = DatabaseValueCodec.EncodeComponent(array);
        long texts = array.OfType<string>().Sum(text => 24L + 2 * text.Length);
        long binaries = array.OfType<byte[]>().Sum(bytes => 24L + bytes.Length);

        // Act
        long decoded = DatabaseRequestMemory.Component(encoded);
        long measured = SqlRequestMemory.Value(encoded);

        // Assert: the prefix and the end of each text or binary cell may count as well.
        long expected = 24 + (long)cellBytes * array.Length + texts + binaries;
        long copy = 96 + 8L * array.Length + (long)boxBytes * array.Cast<object?>().Count(cell => cell is not null) + binaries;
        long slack = 8L * (array.OfType<string>().Count() + array.OfType<byte[]>().Count());
        decoded.ShouldBeInRange(expected, expected + slack);
        (measured - decoded).ShouldBeInRange(copy, copy + slack);
        measured.ShouldBeLessThanOrEqualTo(256L * encoded.Length);
    }

    // The arrays, the bytes of a decoded cell and the bytes of a cell that the statement holds as an object.
    public static TheoryData<Array, int, int> Arrays()
    {
        var data = new TheoryData<Array, int, int>();
        Add<bool>(true);
        Add<sbyte>(-1);
        Add<short>(-1);
        Add(-1);
        Add(-1L);
        Add(1.5f);
        Add(1.5d);
        Add(123.45m);
        Add(new DateOnly(2026, 1, 2));
        Add(new TimeOnly(1, 2, 3));
        Add(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        Add(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(1)));
        Add(TimeSpan.FromMinutes(5));
        Add(Guid.NewGuid());
        data.Add(new string?[] { "", null, "a", "\u00e9\0", new string('x', 1000), new string('\0', 1000) }, IntPtr.Size, 0);
        data.Add(new byte[]?[] { [], null, [0, 1, 2], new byte[1000] }, IntPtr.Size, 0);
        data.Add(Array.Empty<string>(), IntPtr.Size, 0);
        return data;

        void Add<T>(T value) where T : struct
        {
            int box = 2 * IntPtr.Size + (Unsafe.SizeOf<T>() + 7) / 8 * 8;
            data.Add(new T?[] { value, null, value }, Unsafe.SizeOf<T?>(), box);
            data.Add(new T?[1001], Unsafe.SizeOf<T?>(), box);
            // Enough NULL cells for the growth of one byte to reach its largest value.
            data.Add(new T?[65_528], Unsafe.SizeOf<T?>(), box);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Request memory: the estimate of a single value is what it takes once decoded (#2317)")]
    public void Component_Value_ShouldMeasureItsBytes()
    {
        // Arrange
        (object? Value, long Bytes)[] values =
        [
            (null, 0),
            (true, 32),
            (123.45m, 32),
            (new string('a', 1000), 24 + 2000),
            (new string('\0', 1000), 24 + 2000),
            (new byte[1000], 24 + 1000),
            (DatabaseVector.Create(new float[1000]), 56 + 4000),
        ];

        foreach (var (value, bytes) in values)
        {
            // Act
            long measured = DatabaseRequestMemory.Component(DatabaseValueCodec.EncodeComponent(value));

            // Assert: the prefix and the end of the encoding may count as well.
            measured.ShouldBeInRange(bytes, bytes + 8);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Request memory: the limit is the budget, and at least 1 MiB (#2317)")]
    [InlineData(1, 1024 * 1024)]
    [InlineData(limit, limit)]
    public void Limit_Budget_ShouldHaveAFloor(long budget, long expected)
    {
        // Act and assert
        DatabaseRequestMemory.Limit(budget).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Request memory: the estimate of a shape covers the shapes and points it holds (#2317)")]
    public void Component_Shape_ShouldCoverItsParts()
    {
        // Arrange
        var line = DatabaseGeometry.Parse("LINESTRING(" + string.Join(',', Enumerable.Range(0, 10_000).Select(x => $"{x} 1")) + ")");
        var parts = DatabaseGeometry.Parse("GEOMETRYCOLLECTION(" + string.Join(',', Enumerable.Repeat("LINESTRING EMPTY", 4000)) + ")");

        foreach (var shape in new[] { line, parts })
        {
            // Act
            byte[] encoded = DatabaseValueCodec.EncodeComponent(shape);
            long measured = DatabaseRequestMemory.Component(encoded);

            // Assert: a value holds at most 4,096 shapes, however many points it has.
            measured.ShouldBeInRange(SqlSpatial.RetainedBytes(shape), encoded.Length + 112L * 4096);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Request memory: the estimate counts the entry, the headers and the name of each parameter (#2317)")]
    public void Measure_Parameters_ShouldCountEntriesHeadersAndNames()
    {
        // Arrange: the statement and the number of parameters take 16 bytes. A name has six characters.
        byte[] payload = TestWire.ParametersPayload("SELECT 1", 3, DatabaseValueCodec.EncodeComponent(null));

        // Act
        long whole = DatabaseRequestMemory.Measure(payload, SqlRequestMemory.Value);
        long announced = DatabaseRequestMemory.Measure(payload.AsSpan(0, 16), SqlRequestMemory.Value);

        // Assert: parameters that are only announced count nothing.
        whole.ShouldBe(3 * (56 + 72 + 2 * 6));
        announced.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Request memory: an array that the decoder refuses counts no cells (#2317)")]
    [InlineData(-1, 0)]
    [InlineData(65_536, 8192)]
    [InlineData(65_535, 8191)]
    public void Value_ArrayRefusedByTheDecoder_ShouldCountNothing(int count, int nullBytes)
    {
        // Arrange
        byte[] encoded = [(byte)DatabaseType.Array, (byte)DatabaseType.Int32, .. BitConverter.GetBytes(count).Reverse(), .. new byte[nullBytes]];

        // Act and assert
        SqlRequestMemory.Value(encoded).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Request memory: a request that ends early counts what the decoder reads before it reports the fault (#2317)")]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(11)]
    [InlineData(15)]
    [InlineData(40)]
    public void Measure_TruncatedRequest_ShouldNotThrow(int length)
    {
        // Arrange
        byte[] payload = TestWire.ParametersPayload("SELECT 1", 3, DatabaseValueCodec.EncodeComponent(new int?[] { 1, null }));

        // Act
        long whole = DatabaseRequestMemory.Measure(payload, SqlRequestMemory.Value);
        long part = DatabaseRequestMemory.Measure(payload.AsSpan(0, length), SqlRequestMemory.Value);

        // Assert
        part.ShouldBeInRange(0, whole - 1);
    }
}
