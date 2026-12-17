using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Protocol.Internal;
using Assimalign.Cohesion.Database.Graph.Protocol.Tests.TestObjects;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Protocol.Tests;

public sealed class GraphEncodingMessagesTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Protocol] - Headers refuse spatial and SQL array columns")]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    public void ResultHeader_UnsupportedType_ShouldRejectEncodingAndDecoding(byte tag)
    {
        Should.Throw<ProtocolException>(() => new GraphProtocolResultHeaderMessage([("a", tag)]).Encode());
        var bytes = new GraphProtocolResultHeaderMessage([("a", 4)]).Encode();
        bytes[^1] = tag;
        Should.Throw<ProtocolException>(() => GraphProtocolResultHeaderMessage.Decode(bytes));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Only a scalar tag identifies a SQL array inside a list")]
    public void Decode_List_ShouldDistinguishArraysFromScalarTags()
    {
        var list = new int?[] { 1, null };
        byte[] encoded = GraphValueCodec.Encode(list);
        GraphValueEncoding.Measure<CountingGraphEncodingMessages>(list).ShouldBe(encoded.Length);
        GraphValueEncoding.Decode<CountingGraphEncodingMessages>(encoded).ContainsArray.ShouldBeFalse();
        GraphValueCodec.Decode(encoded).ShouldBeOfType<object?[]>().ShouldBe(new object?[] { 1, null });

        var ids = GraphValueCodec.Encode(new[] { Guid.Empty });
        ids[0].ShouldBe((byte)1);
        GraphValueCodec.Decode(ids).ShouldBeOfType<object?[]>().ShouldBe(new object?[] { Guid.Empty });

        byte[] cell = DatabaseValueCodec.EncodeComponent(list);
        byte[] raw = [1, 1, 0, 0, 0, 0, (byte)cell.Length, 0, 0, 0, .. cell];
        GraphValueEncoding.Decode<CountingGraphEncodingMessages>(raw).ContainsArray.ShouldBeTrue();
        Should.Throw<ProtocolException>(() => GraphValueCodec.Decode(raw));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Binary values retain the binary scalar tag")]
    public void Encode_BinaryParameter_ShouldPreserveBinaryBytes()
    {
        byte[] binary = [0, 255];
        var encoded = GraphValueCodec.Encode(binary);
        encoded[5].ShouldBe((byte)DatabaseType.Binary);
        GraphValueCodec.Encode(new sbyte[] { 0, -1 }).ShouldBe(encoded);
        GraphValueCodec.Decode(encoded).ShouldBeOfType<byte[]>().ShouldBe(binary);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - A nested vector uses its own value tag")]
    public void Decode_VectorInComposite_ShouldRoundTripAndMeasureExactly()
    {
        object?[] parameter = [new Dictionary<string, object?> { ["v"] = DatabaseVector.Create([1f, 2f]) }];
        byte[] encoded = GraphValueCodec.Encode(parameter);
        GraphValueEncoding.Measure<CountingGraphEncodingMessages>(parameter).ShouldBe(encoded.Length);
        var decoded = GraphValueEncoding.Decode<CountingGraphEncodingMessages>(encoded);
        decoded.ContainsVector.ShouldBeFalse();
        var list = GraphValueCodec.Decode(encoded).ShouldBeOfType<object?[]>();
        var map = list[0].ShouldBeAssignableTo<IReadOnlyDictionary<string, object?>>();
        map!["v"].ShouldBe(DatabaseVector.Create([1f, 2f]));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Successful size and codec operations perform zero message lookups")]
    public void Encoding_ValidValues_ShouldPerformZeroMessageLookups()
    {
        // Arrange
        object?[] scalars = [null, true, (sbyte)-1, (short)-2, 3, 4L, 0.1f, 0.1d, 1.20m,
            "é\0", new byte[] { 0, 1 }, (byte)1, (ushort)2, 3U, ulong.MaxValue,
            DateOnly.MinValue, TimeOnly.MinValue, DateTime.UnixEpoch, DateTimeOffset.UnixEpoch,
            TimeSpan.Zero, Guid.Empty];
        object?[] values = [.. scalars, scalars,
            new Dictionary<string, object?> { ["nested"] = scalars }];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        var scalarWriter = new DatabaseKeyWriter(32);
        CountingGraphEncodingMessages.Reset();

        // Act
        foreach (object? scalar in scalars)
        {
            GraphValueEncoding.ScalarLength<CountingGraphEncodingMessages>(scalar);
        }
        foreach (object? value in values)
        {
            int measured = GraphValueEncoding.Measure<CountingGraphEncodingMessages>(value);
            byte[] encoded = GraphValueEncoding.Encode<CountingGraphEncodingMessages>(value);
            GraphValueEncoding.Decode<CountingGraphEncodingMessages>(encoded);
            stream.SetLength(0);
            stream.Position = 0;
            int count = 0;
            GraphValueEncoding.Write<CountingGraphEncodingMessages>(writer, value, 0, ref count, scalarWriter);
            stream.Length.ShouldBe(measured);
            encoded.Length.ShouldBe(measured);
        }

        // Assert
        CountingGraphEncodingMessages.LookupCount.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Failures look up only their message using the current UI culture")]
    public void Encoding_FailureAfterCultureChange_ShouldLookUpOnlyCurrentMessage()
    {
        // Arrange
        CultureInfo original = CultureInfo.CurrentUICulture;
        try
        {
            // Act / Assert
            foreach (string culture in new[] { "en-US", "fr-FR" })
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                CountingGraphEncodingMessages.Reset();
                Should.Throw<DatabaseTypeException>(() =>
                    GraphValueEncoding.Encode<CountingGraphEncodingMessages>(new object()))
                    .Message.ShouldBe("CompositeRequired:" + culture);
                CountingGraphEncodingMessages.LookupCount.ShouldBe(1);

                CountingGraphEncodingMessages.Reset();
                Should.Throw<ProtocolException>(() =>
                    GraphValueEncoding.Decode<CountingGraphEncodingMessages>(Array.Empty<byte>()))
                    .Message.ShouldBe("CompositeMalformed:" + culture);
                CountingGraphEncodingMessages.LookupCount.ShouldBe(1);

                CountingGraphEncodingMessages.Reset();
                Should.Throw<DatabaseTypeException>(() =>
                    GraphValueEncoding.Measure<CountingGraphEncodingMessages>(new object?[GraphValueEncoding.MaxValueCount]))
                    .Message.ShouldBe("CompositeLimit:" + culture);
                CountingGraphEncodingMessages.LookupCount.ShouldBe(1);
            }
        }
        finally { CultureInfo.CurrentUICulture = original; }
    }
}
