using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Protocol;

// Shared source uses the Database test namespace so each model can supply its own listener and writer.
namespace Assimalign.Cohesion.Database.Tests;

internal static partial class TestWire
{
    internal static async Task RunAsync(Func<ProtocolChannel, DatabaseServerSession, CancellationToken, Task> test)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder().AddDatabase("app")
            .AddServer(options => options.Listener = listener).BuildAsync(token);
        var server = engine.Servers.Single();
        await server.StartAsync(token);
        await ConnectAsync(listener, "app", channel => test(channel, server.Sessions.Single(), token), token);
    }

    // Opens a session of the principal "tester" and closes its connection after the test.
    internal static async Task ConnectAsync(InMemoryConnectionListener listener, string database,
        Func<ProtocolChannel, Task> test, CancellationToken token)
    {
        await using var connection = await listener.CreateFactory().ConnectAsync(listener.EndPoint, token);
        await using var channel = new ProtocolChannel(connection.AsStream(), Family, leaveOpen: true);
        var startup = new ProtocolStartupMessage(ProtocolVersion.Current, database, "tester");
        await SendAsync(channel, ProtocolMessageType.Startup, startup.Encode(), token);
        await ReadAsync(channel, ProtocolMessageType.Authenticate, token);
        await SendAsync(channel, ProtocolMessageType.AuthenticateResponse, ReadOnlyMemory<byte>.Empty, token);
        await ReadAsync(channel, ProtocolMessageType.Ready, token);
        await test(channel);
    }

    // Asks for a session of the principal "tester" and reads the refusal up to the end of the connection.
    // The callback runs when the server has found the database and waits for the client's answer.
    internal static async Task<(string Message, ProtocolDiagnostic[] Diagnostics)> ReadRefusalAsync(
        InMemoryConnectionListener listener, string database, ProtocolErrorCode expected, CancellationToken token, Func<ValueTask>? challenged = null)
    {
        await using var connection = await listener.CreateFactory().ConnectAsync(listener.EndPoint, token);
        await using var channel = new ProtocolChannel(connection.AsStream(), Family, leaveOpen: true);
        var startup = new ProtocolStartupMessage(ProtocolVersion.Current, database, "tester");
        await SendAsync(channel, ProtocolMessageType.Startup, startup.Encode(), token);
        if (expected != ProtocolErrorCode.Internal)
        {
            await ReadAsync(channel, ProtocolMessageType.Authenticate, token);
            if (challenged is not null) { await challenged(); }

            await SendAsync(channel, ProtocolMessageType.AuthenticateResponse, ReadOnlyMemory<byte>.Empty, token);
        }

        ProtocolDiagnostic[] diagnostics = [];
        if (expected is ProtocolErrorCode.Unavailable or ProtocolErrorCode.NotAuthorized)
        {
            var frame = await ReadAsync(channel, ProtocolMessageType.Diagnostics, token);
            diagnostics = [.. ProtocolDiagnosticsMessage.Decode(frame.Payload.Span).Entries];
        }

        var error = ProtocolErrorMessage.Decode((await ReadAsync(channel, ProtocolMessageType.Error, token)).Payload.Span);
        error.Code.ShouldBe(expected);
        (await channel.Reader.ReadFrameAsync(token)).ShouldBeNull();
        return (error.Message, diagnostics);
    }

    internal static async Task SendAsync(ProtocolChannel channel, ProtocolMessageType type,
        ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        await channel.Writer.WriteFrameAsync(new(type, payload), token);
        await channel.Writer.FlushAsync(token);
    }

    internal static async Task<ProtocolFrame> ReadAsync(ProtocolChannel channel, ProtocolMessageType type,
        CancellationToken token)
    {
        var frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
        frame.Type.ShouldBe(type);
        return frame;
    }

    // Build the ASCII frame in place. The client and server share the child's heap.
    internal static byte[] ExecutePayload(string prefix, string unit, string suffix, int size,
        ReadOnlySpan<byte> parameters = default)
    {
        byte[] payload = new byte[size];
        Span<byte> text = payload.AsSpan(4, size - 8 - parameters.Length);
        BinaryPrimitives.WriteInt32BigEndian(payload, text.Length);
        int position = Encoding.ASCII.GetBytes(prefix, text);
        byte[] repeated = Encoding.ASCII.GetBytes(unit);
        while (position + repeated.Length + suffix.Length <= text.Length)
        {
            repeated.CopyTo(text[position..]);
            position += repeated.Length;
        }
        position += Encoding.ASCII.GetBytes(suffix, text[position..]);
        text[position..].Fill((byte)' ');
        // Documents sends a JSON object. Graph and Key-Value send a count of zero.
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(4 + text.Length), parameters.Length);
        parameters.CopyTo(payload.AsSpan(8 + text.Length));
        return payload;
    }

    // An answer up to and with its last frame.
    internal static async Task<List<ProtocolFrame>> ReadThroughAsync(ProtocolChannel channel, ProtocolMessageType last,
        CancellationToken token)
    {
        var frames = new List<ProtocolFrame>();
        do { frames.Add((await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull()); }
        while (frames[^1].Type != last);
        return frames;
    }

    // An execute request of SQL, Key-Value or Graph with one value under many names: p00000, p00001 and so on.
    internal static byte[] ParametersPayload(string statement, int count, ReadOnlySpan<byte> value)
    {
        const int nameLength = 6;
        byte[] text = Encoding.ASCII.GetBytes(statement);
        byte[] payload = new byte[4 + text.Length + 4 + count * (4 + nameLength + 4 + value.Length)];
        var target = payload.AsSpan();
        Write(ref target, text);
        BinaryPrimitives.WriteInt32BigEndian(target, count);
        target = target[4..];
        for (int i = 0; i < count; i++)
        {
            Write(ref target, Encoding.ASCII.GetBytes("p" + i.ToString("x5", CultureInfo.InvariantCulture)));
            Write(ref target, value);
        }
        return payload;

        static void Write(ref Span<byte> target, ReadOnlySpan<byte> bytes)
        {
            BinaryPrimitives.WriteInt32BigEndian(target, bytes.Length);
            bytes.CopyTo(target[4..]);
            target = target[(4 + bytes.Length)..];
        }
    }

    // How many of these parameters a request of the largest size holds.
    internal static int ParametersPerFrame(int valueLength)
        => ((int)ProtocolFrameHeader.MaxPayloadLength - 1024) / (14 + valueLength);
}
