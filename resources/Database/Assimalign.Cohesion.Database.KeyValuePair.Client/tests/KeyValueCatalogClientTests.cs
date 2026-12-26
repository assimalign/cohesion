using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Client.Tests;

public sealed class KeyValueCatalogClientTests
{
    private const string databaseName = "catalog";

    private static readonly (string Name, byte Type)[] _keySpaceColumns =
    [
        ("database_name", (byte)DatabaseType.String),
        ("keyspace_id", (byte)DatabaseType.Int64),
        ("entry_space_format_version", (byte)DatabaseType.Int32),
        ("primary_index_name", (byte)DatabaseType.String),
        ("index_kind", (byte)DatabaseType.String),
        ("is_unique", (byte)DatabaseType.Boolean),
    ];

    private static readonly (string Name, byte Type)[] _statisticsColumns =
    [
        ("entry_count", (byte)DatabaseType.Int64),
        ("approximate_bytes", (byte)DatabaseType.Int64),
    ];

    private static readonly (string Name, byte Type)[] _writeColumns =
    [
        ("applied", (byte)DatabaseType.Boolean),
        ("etag", (byte)DatabaseType.Int64),
    ];

    private static readonly (string Name, byte Type)[] _functionColumns =
    [
        ("name", (byte)DatabaseType.String),
        ("parameter_types", (byte)DatabaseType.Binary),
        ("return_type", (byte)DatabaseType.Int8),
        ("called_on_null_input", (byte)DatabaseType.Boolean),
    ];

    [Theory(DisplayName = "Cohesion Test [KeyValuePair.Client] - Catalog rows match the session before writes, after writes, and after reopen")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Catalog_FreshWrittenAndReopened_ShouldMatchTypedRequests(bool tcp, bool registerFunctions)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("cohesion-kv-catalog-");

        try
        {
            await using (var engine = await BuildEngineAsync(root.FullName, registerFunctions, token))
            {
                var database = await engine.CreateDatabaseAsync(databaseName, token);
                await AssertDatabaseCatalogAsync(database, tcp, registerFunctions, reopened: false, token);
            }

            await using (var engine = await BuildEngineAsync(root.FullName, registerFunctions, token))
            {
                var database = await engine.OpenDatabaseAsync(databaseName, token);
                await AssertDatabaseCatalogAsync(database, tcp, registerFunctions, reopened: true, token);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory(DisplayName = "Cohesion Test [KeyValuePair.Client] - GetFunctionsAsync works with an empty capability list")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetFunctionsAsync_EmptyCapabilityList_ShouldServeRequestAndKeySpaces(bool tcp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        await using var listener = CreateListener(tcp);
        await listener.BindAsync(token);
        await using var client = CreateClient(listener);
        Task peer = ServeAsync(listener, KeyValueProtocol.Family, async channel =>
        {
            await ExpectFunctionListAsync(channel, token);
            await WriteResultAsync(channel, _functionColumns,
                ["Describe", new byte[] { (byte)DatabaseType.Int64 }, (sbyte)DatabaseType.String, false], token);
            await ExpectKeySpacesAsync(channel, token);
            await WriteResultAsync(channel, _keySpaceColumns, KeySpaceRow(), token);
        }, token);
        await using var connection = await client.ConnectAsync(token);

        (await connection.GetFunctionsAsync(token)).ShouldHaveSingleItem().ParameterTypes.ShouldBe([DatabaseType.Int64]);
        connection.IsOpen.ShouldBeTrue();
        (await connection.GetKeySpacesAsync(token)).ShouldHaveSingleItem().DatabaseName.ShouldBe(databaseName);
        await peer.WaitAsync(token);
    }

    [Theory(DisplayName = "Cohesion Test [KeyValuePair.Client] - Malformed KEYSPACES shapes leave the connection usable")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetKeySpacesAsync_MalformedShapes_ShouldRefuseAndKeepConnection(bool tcp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        await using var listener = CreateListener(tcp);
        await listener.BindAsync(token);
        await using var client = CreateClient(listener);
        var wrongType = _keySpaceColumns.ToArray();
        wrongType[1].Type = (byte)DatabaseType.Int32;
        var reordered = _keySpaceColumns.ToArray();
        (reordered[0], reordered[3]) = (reordered[3], reordered[0]);
        var wrongValue = KeySpaceRow();
        wrongValue[1] = 1;
        (IReadOnlyList<(string Name, byte Type)> Columns, object?[] Row, long Affected)[] malformed =
        [
            (_keySpaceColumns[..^1], KeySpaceRow(), -1),
            (wrongType, KeySpaceRow(), -1),
            (reordered, KeySpaceRow(), -1),
            (_keySpaceColumns, KeySpaceRow()[..^1], -1),
            (_keySpaceColumns, wrongValue, -1),
            (_keySpaceColumns, KeySpaceRow(), 1),
        ];
        Task peer = ServeAsync(listener, KeyValueProtocol.Family, async channel =>
        {
            foreach (var (columns, row, affected) in malformed)
            {
                await ExpectKeySpacesAsync(channel, token);
                await WriteResultAsync(channel, columns, row, token, affected);
            }

            await ExpectKeySpacesAsync(channel, token);
            await WriteResultAsync(channel, _keySpaceColumns, KeySpaceRow(), token);
        }, token);
        await using var connection = await client.ConnectAsync(token);

        for (int index = 0; index < malformed.Length; index++)
        {
            var error = await Should.ThrowAsync<KeyValueClientException>(async () => await connection.GetKeySpacesAsync(token));
            error.Kind.ShouldBe(KeyValueClientErrorKind.MalformedResult);
            error.ConnectionUsable.ShouldBeTrue();
            connection.IsOpen.ShouldBeTrue();
        }

        (await connection.GetKeySpacesAsync(token)).ShouldHaveSingleItem().PrimaryIndexName.ShouldBe("key");
        await peer.WaitAsync(token);
    }

    [Theory(DisplayName = "Cohesion Test [KeyValuePair.Client] - Function metadata refuses unsupported parameter types and keeps the connection")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetFunctionsAsync_InvalidSignature_ShouldRefuseAndKeepConnection(bool tcp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        await using var listener = CreateListener(tcp);
        await listener.BindAsync(token);
        await using var client = CreateClient(listener);
        Task peer = ServeAsync(listener, KeyValueProtocol.Family, async channel =>
        {
            await ExpectFunctionListAsync(channel, token);
            await WriteResultAsync(channel, _functionColumns,
                ["Describe", new byte[] { (byte)DatabaseType.Vector }, (sbyte)DatabaseType.String, false], token);
            await ExpectFunctionListAsync(channel, token);
            await WriteResultAsync(channel, _functionColumns,
                ["Describe", new byte[] { (byte)DatabaseType.Int64 }, (sbyte)DatabaseType.String, false], token);
        }, token);
        await using var connection = await client.ConnectAsync(token);

        var error = await Should.ThrowAsync<KeyValueClientException>(async () => await connection.GetFunctionsAsync(token));

        error.Kind.ShouldBe(KeyValueClientErrorKind.MalformedResult);
        error.ConnectionUsable.ShouldBeTrue();
        connection.IsOpen.ShouldBeTrue();
        (await connection.GetFunctionsAsync(token)).ShouldHaveSingleItem().ParameterTypes.ShouldBe([DatabaseType.Int64]);
        await peer.WaitAsync(token);
    }

    [Theory(DisplayName = "Cohesion Test [KeyValuePair.Client] - GetStatisticsAsync works with an empty capability list")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetStatisticsAsync_EmptyCapabilityList_ShouldServeRequestAndKeySpaces(bool tcp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        await using var listener = CreateListener(tcp);
        await listener.BindAsync(token);
        await using var client = CreateClient(listener);
        Task peer = ServeAsync(listener, KeyValueProtocol.Family, async channel =>
        {
            await ExpectStatisticsAsync(channel, token);
            await WriteResultAsync(channel, _statisticsColumns, [3L, 11L], token);
            await ExpectKeySpacesAsync(channel, token);
            await WriteResultAsync(channel, _keySpaceColumns, KeySpaceRow(), token);
        }, token);
        await using var connection = await client.ConnectAsync(token);

        (await connection.GetStatisticsAsync(token)).EntryCount.ShouldBe(3);
        connection.IsOpen.ShouldBeTrue();
        (await connection.GetKeySpacesAsync(token)).ShouldHaveSingleItem().DatabaseName.ShouldBe(databaseName);
        await peer.WaitAsync(token);
    }

    [Theory(DisplayName = "Cohesion Test [KeyValuePair.Client] - Invalid statistics results are fully consumed before refusal")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetStatisticsAsync_MalformedResults_ShouldKeepConnection(bool tcp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        await using var listener = CreateListener(tcp);
        await listener.BindAsync(token);
        await using var client = CreateClient(listener);
        var wrongType = _statisticsColumns.ToArray();
        wrongType[0].Type = (byte)DatabaseType.Int32;
        (IReadOnlyList<(string Name, byte Type)> Columns, object?[] Row, int Count, long Affected)[] malformed =
        [
            (_statisticsColumns.Reverse().ToArray(), [1L, 2L], 1, -1),
            (wrongType, [1L, 2L], 1, -1),
            (_statisticsColumns, [1L], 1, -1),
            (_statisticsColumns, [1, 2L], 1, -1),
            (_statisticsColumns, [1L, null], 1, -1),
            (_statisticsColumns, [-1L, 2L], 1, -1),
            (_statisticsColumns, [1L, -2L], 1, -1),
            (_statisticsColumns, [1L, 2L], 0, -1),
            (_statisticsColumns, [1L, 2L], 2, -1),
            (_statisticsColumns, [1L, 2L], 1, 0),
        ];
        Task peer = ServeAsync(listener, KeyValueProtocol.Family, async channel =>
        {
            foreach (var (columns, row, count, affected) in malformed)
            {
                await ExpectStatisticsAsync(channel, token);
                await WriteResultAsync(channel, columns, row, token, affected, count);
            }

            await ExpectStatisticsAsync(channel, token);
            await WriteResultAsync(channel, _statisticsColumns, [3_000_000_000L, 10_000_000_000L], token);
        }, token);
        await using var connection = await client.ConnectAsync(token);

        for (int index = 0; index < malformed.Length; index++)
        {
            var error = await Should.ThrowAsync<KeyValueClientException>(async () => await connection.GetStatisticsAsync(token));
            error.Kind.ShouldBe(KeyValueClientErrorKind.MalformedResult);
            error.ConnectionUsable.ShouldBeTrue();
            connection.IsOpen.ShouldBeTrue();
        }

        var result = await connection.GetStatisticsAsync(token);
        (result.EntryCount, result.ApproximateBytes).ShouldBe((3_000_000_000L, 10_000_000_000L));
        await peer.WaitAsync(token);
    }

    [Theory(DisplayName = "Cohesion Test [KeyValuePair.Client] - A result row whose bytes cannot be decoded is a protocol violation")]
    [InlineData(200)]
    [InlineData((int)DatabaseType.Int64, 1, 2)]
    [InlineData((int)DatabaseType.String, 0, 65)]
    [InlineData((int)DatabaseType.String, 0, 255, 0, 0)]
    [InlineData((int)DatabaseType.Date, 255, 255, 255, 255)]
    public async Task GetStatisticsAsync_UndecodableRow_ShouldReportProtocolViolationAndDiscard(params int[] row)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        await using var listener = CreateListener(tcp: false);
        await listener.BindAsync(token);
        await using var client = CreateClient(listener);
        Task peer = ServeAsync(listener, KeyValueProtocol.Family, async channel =>
        {
            await ExpectStatisticsAsync(channel, token);
            await WriteFrameAsync(channel, (ProtocolMessageType)KeyValueProtocolMessageType.ResultHeader,
                new ProtocolResultHeaderMessage(_statisticsColumns).Encode(), token);
            await WriteFrameAsync(channel, (ProtocolMessageType)KeyValueProtocolMessageType.ResultRow,
                row.Select(value => (byte)value).ToArray(), token);
        }, token);
        await using var connection = await client.ConnectAsync(token);

        // Act
        var error = await Should.ThrowAsync<KeyValueClientException>(async () => await connection.GetStatisticsAsync(token));

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
        error.ConnectionUsable.ShouldBeFalse();
        connection.IsOpen.ShouldBeFalse();
        await peer.WaitAsync(token);
    }

    [Fact(DisplayName = "Cohesion Test [KeyValuePair.Client] - Malformed WRITE shapes leave the connection usable")]
    public async Task WriteAsync_MalformedShapes_ShouldRefuseAndKeepConnection()
    {
        // Arrange: one row too few, one too many, and rows without an outcome.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        await using var listener = CreateListener(tcp: false);
        await listener.BindAsync(token);
        await using var client = CreateClient(listener);
        KeyValueWrite[] writes = [KeyValueWrite.Put(new byte[] { 1 }, new byte[] { 2 }), KeyValueWrite.Delete(new byte[] { 3 })];
        (object?[] Row, int Count)[] malformed = [([true, 1L], 1), ([true, 1L], 3), ([true], 2), ([1L, true], 2), ([true, 1], 2)];
        Task peer = ServeAsync(listener, KeyValueProtocol.Family, async channel =>
        {
            foreach (var (row, count) in malformed.Append(([true, 1L], 2)))
            {
                (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
                await WriteResultAsync(channel, _writeColumns, row, token, affected: 2, rowCount: count);
            }
        }, token);
        await using var connection = await client.ConnectAsync(token);

        // Act / Assert
        for (int index = 0; index < malformed.Length; index++)
        {
            var failure = await Should.ThrowAsync<KeyValueClientException>(async () => await connection.WriteAsync(writes, token));
            failure.Kind.ShouldBe(KeyValueClientErrorKind.MalformedResult);
            failure.Message.ShouldBe("The server's result for 'WRITE' does not match the key-value result contract (expected one [applied, etag] row for each write).");
            connection.IsOpen.ShouldBeTrue();
        }

        (await connection.WriteAsync(writes, token)).ShouldBe([new(true, 1), new(true, 1)]);
        await peer.WaitAsync(token);
    }

    private static ValueTask<KeyValueDatabaseEngine> BuildEngineAsync(string root, bool registerFunctions, CancellationToken token)
    {
        var builder = KeyValueDatabaseEngine.CreateBuilder("catalog");
        builder.Options.RootPath = root;
        if (registerFunctions)
        {
            builder.Functions.Add(KeyValueFunction.Create<int, string?, string?>("Describe", (_, text) => text));
            builder.Functions.Add(KeyValueFunction.Create<string?, int?, long?>("Describe", (_, count) => count,
                KeyValueNullBehavior.CalledOnNullInput));
            builder.Functions.Add(KeyValueFunction.Create<bool>("Ready", () => true));
        }

        return builder.BuildAsync(token);
    }

    private static async Task AssertDatabaseCatalogAsync(KeyValueDatabase database, bool tcp, bool registerFunctions,
        bool reopened, CancellationToken token)
    {
        await using var listener = CreateListener(tcp);
        await using var server = KeyValueDatabaseServer.Create(database.Engine, new() { Listener = listener });
        await server.StartAsync(token);
        await using var client = CreateClient(listener);
        await using var connection = await client.ConnectAsync(token);
        await using var session = await database.CreateSessionAsync(token);

        await AssertCatalogRowsAsync(session, connection, registerFunctions, token);
        var kept = "kept"u8.ToArray();
        var removed = "removed"u8.ToArray();
        var rolledBack = "rolled-back"u8.ToArray();
        var value = "updated"u8.ToArray();

        await AssertStatisticsAsync(reopened ? 1 : 0, reopened ? 11 : 0);
        if (!reopened)
        {
            await connection.PutAsync(kept, "old"u8.ToArray(), token);
            await AssertStatisticsAsync(1, 7);
            await connection.PutAsync(kept, value, token);
            await AssertStatisticsAsync(1, 11);
            await connection.PutAsync(removed, value, token);
            await AssertStatisticsAsync(2, 25);
            (await connection.TryDeleteAsync(removed, token)).ShouldBeTrue();
            await AssertStatisticsAsync(1, 11);
            (await connection.TryDeleteAsync(removed, token)).ShouldBeFalse();
            await AssertStatisticsAsync(1, 11);
            await AssertCatalogRowsAsync(session, connection, registerFunctions, token);

            await using var transaction = await session.BeginTransactionAsync(token);
            await database.PutAsync(session, rolledBack, value, cancellationToken: token);
            await AssertCatalogRowsAsync(session, connection, registerFunctions, token);
            (await connection.GetStatisticsAsync(token)).EntryCount.ShouldBe(1);
            await transaction.RollbackAsync(token);
            await AssertStatisticsAsync(1, 11);
            await AssertCatalogRowsAsync(session, connection, registerFunctions, token);
        }

        (await connection.GetAsync(kept, token)).ShouldNotBeNull().Value.ToArray().ShouldBe(value);
        (await connection.ExistsAsync(removed, token)).ShouldBeFalse();
        (await connection.ExistsAsync(rolledBack, token)).ShouldBeFalse();

        async Task AssertStatisticsAsync(long entries, long bytes)
        {
            var expected = (await ReadRowsAsync(session, new KeyValueStatisticsRequest(),
                row => (row.GetInt64(0), row.GetInt64(1)), token)).ShouldHaveSingleItem();
            expected.ShouldBe((entries, bytes));
            var actual = await connection.GetStatisticsAsync(token);
            (actual.EntryCount, actual.ApproximateBytes).ShouldBe(expected);
        }
    }

    private static async Task AssertCatalogRowsAsync(KeyValueDatabaseSession session, KeyValueConnection connection,
        bool registerFunctions, CancellationToken token)
    {
        var keySpaces = await ReadRowsAsync(session, new KeyValueKeySpacesRequest(),
            row => (row.GetString(0), row.GetInt64(1), row.GetInt32(2), row.GetString(3), row.GetString(4), row.GetBoolean(5)), token);
        keySpaces.ShouldHaveSingleItem().ShouldBe((databaseName, 1L, 5, "key", "BTree", true));
        var clientSpaces = await connection.GetKeySpacesAsync(token);
        clientSpaces.Select(row => ((string?)row.DatabaseName, row.KeySpaceId, row.EntrySpaceFormatVersion,
            (string?)row.PrimaryIndexName, (string?)row.IndexKind, row.IsUnique)).ShouldBe(keySpaces);

        var functions = await ReadRowsAsync(session, new KeyValueFunctionsRequest(),
            row => (Name: row.GetString(0), Parameters: row.GetBytes(1), ReturnType: row.GetValue(2).ShouldBeOfType<sbyte>(),
                CalledOnNull: row.GetBoolean(3)), token);
        var clientFunctions = await connection.GetFunctionsAsync(token);
        clientFunctions.Count.ShouldBe(functions.Count);

        if (!registerFunctions)
        {
            clientFunctions.ShouldBeEmpty();
            return;
        }

        for (int index = 0; index < functions.Count; index++)
        {
            var row = clientFunctions[index];
            var expected = functions[index];
            (row.Name.Value, row.ReturnType, row.CalledOnNullInput).ShouldBe((expected.Name, (DatabaseType)expected.ReturnType, expected.CalledOnNull));
            row.ParameterTypes.Select(type => (byte)type).ShouldBe(expected.Parameters.ToArray());
        }

        clientFunctions.Select(row => (row.Name.Value, row.ReturnType, row.CalledOnNullInput)).ShouldBe(
            [("Describe", DatabaseType.String, false), ("Describe", DatabaseType.Int64, true), ("Ready", DatabaseType.Boolean, false)]);
        clientFunctions[0].ParameterTypes.ShouldBe([DatabaseType.Int32, DatabaseType.String]);
        clientFunctions[1].ParameterTypes.ShouldBe([DatabaseType.String, DatabaseType.Int32]);
        clientFunctions[2].ParameterTypes.ShouldBeEmpty();
    }

    private static async Task<List<T>> ReadRowsAsync<T>(KeyValueDatabaseSession session, KeyValueRequest request,
        Func<DatabaseRow, T> project, CancellationToken token)
    {
        await using var result = (await session.ExecuteAsync(request, token)).ShouldBeAssignableTo<DatabaseResultSet>();
        result.AffectedCount.ShouldBe(-1);
        var rows = new List<T>();
        await foreach (var row in result.GetRowsAsync(token))
        {
            rows.Add(project(row));
        }
        return rows;
    }

    private static IDuplexConnectionListener CreateListener(bool tcp)
        => tcp ? TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0))
            : new InMemoryConnectionListener();

    private static KeyValueClient CreateClient(IDuplexConnectionListener listener)
        => KeyValueClient.Create(new()
        {
            Settings = new DatabaseConnectionSettings { Database = databaseName, Principal = "catalog", EndPoint = listener.EndPoint },
            ConnectionFactory = listener is InMemoryConnectionListener inMemory ? inMemory.CreateFactory() : new TcpConnectionFactory(),
        });

    private static async Task ServeAsync(IDuplexConnectionListener listener, ProtocolMessageFamily family,
        Func<ProtocolChannel, Task> exchange, CancellationToken token)
    {
        await using var transport = await listener.AcceptAsync(token);
        await using var channel = new ProtocolChannel(transport.AsStream(), family);
        var startup = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
        startup.Type.ShouldBe(ProtocolMessageType.Startup);
        var offer = ProtocolStartupMessage.Decode(startup.Payload.Span);
        offer.Capabilities.ShouldBeEmpty();
        await WriteFrameAsync(channel, ProtocolMessageType.Authenticate, ReadOnlyMemory<byte>.Empty, token);
        (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull().Type.ShouldBe(ProtocolMessageType.AuthenticateResponse);
        var ready = channel.Negotiate(offer.Version, offer.Capabilities);
        await WriteFrameAsync(channel, ProtocolMessageType.Ready, ready.Encode(), token);
        await exchange(channel);
    }

    private static async Task ExpectKeySpacesAsync(ProtocolChannel channel, CancellationToken token)
    {
        var frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
        frame.Type.ShouldBe((ProtocolMessageType)KeyValueProtocolMessageType.Execute);
        var request = ProtocolExecuteMessage.Decode(frame.Payload.Span);
        request.Statement.ShouldBe("KEYSPACES");
        request.Parameters.ShouldBeEmpty();
    }

    private static async Task ExpectFunctionListAsync(ProtocolChannel channel, CancellationToken token)
    {
        var frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
        frame.Type.ShouldBe((ProtocolMessageType)KeyValueProtocolMessageType.ListFunctions);
        frame.Payload.IsEmpty.ShouldBeTrue();
    }

    private static async Task ExpectStatisticsAsync(ProtocolChannel channel, CancellationToken token)
    {
        var frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
        frame.Type.ShouldBe((ProtocolMessageType)KeyValueProtocolMessageType.Statistics);
        frame.Payload.IsEmpty.ShouldBeTrue();
    }

    private static object?[] KeySpaceRow() => [databaseName, 1L, 5, "key", "BTree", true];

    private static async Task WriteResultAsync(ProtocolChannel channel, IReadOnlyList<(string Name, byte Type)> columns,
        object?[] row, CancellationToken token, long affected = -1, int rowCount = 1)
    {
        var header = new ProtocolResultHeaderMessage(columns);
        await WriteFrameAsync(channel, (ProtocolMessageType)KeyValueProtocolMessageType.ResultHeader, header.Encode(), token);
        var writer = new DatabaseKeyWriter();
        foreach (var value in row)
        {
            DatabaseValueCodec.Append(writer, value);
        }
        for (int index = 0; index < rowCount; index++)
        {
            await WriteFrameAsync(channel, (ProtocolMessageType)KeyValueProtocolMessageType.ResultRow, writer.ToArray(), token);
        }
        await WriteFrameAsync(channel, (ProtocolMessageType)KeyValueProtocolMessageType.ResultComplete,
            new ProtocolResultCompleteMessage(affected).Encode(), token);
    }

    private static async ValueTask WriteFrameAsync(ProtocolChannel channel, ProtocolMessageType type,
        ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        await channel.Writer.WriteFrameAsync(new(type, payload), token);
        await channel.Writer.FlushAsync(token);
    }
}
