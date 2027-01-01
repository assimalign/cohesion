using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Protocol;

// Shared source uses the Database test namespace so each model can supply its request and row type.
namespace Assimalign.Cohesion.Database.Tests;

/// <summary>
/// Exercises each model's server with a real result and records sends at the pipe boundary.
/// </summary>
public sealed class DatabaseWireBatchTests
{
    [Theory(DisplayName = "Cohesion Test [Database] - Result frames share writes up to 64 KiB")]
    [InlineData(1)]
    [InlineData(10_000)]
    public Task ExecuteAsync_ReadyRows_ShouldFillBatchesByBytes(int count)
        => TestWire.RunBatchAsync(async (channel, session, transport, token) =>
        {
            // Arrange
            var rows = new WireRows(count, token);
            var query = await TestWire.PrepareQueryAsync(session, rows, token);

            // Act
            await TestWire.SendAsync(channel, query.Request.Type, query.Request.Payload, token);
            var frames = await TestWire.ReadThroughAsync(channel, query.Last, token);

            // Assert: pack complete frames in order. A 32-frame cap would send 313 batches.
            rows.Disposed.ShouldBeTrue();
            frames.Count(frame => frame.Type == query.Row).ShouldBe(count);
            var expected = new List<int>();
            int bytes = 0;
            foreach (var frame in frames)
            {
                int length = ProtocolFrameHeader.Size + frame.Payload.Length;
                if (bytes + length > 65_536)
                {
                    expected.Add(bytes);
                    bytes = 0;
                }
                bytes += length;
            }
            expected.Add(bytes);
            transport.Writes.ShouldBe(expected);
        });

    [Fact(DisplayName = "Cohesion Test [Database] - A pending row releases earlier rows before the result ends")]
    public Task ExecuteAsync_PendingRow_ShouldSendAvailableRows()
        => TestWire.RunBatchAsync(async (channel, session, transport, token) =>
        {
            // Arrange
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var rows = new WireRows(2, token, release.Task);
            var query = await TestWire.PrepareQueryAsync(session, rows, token);

            // Act: the second row cannot be produced until the peer has read the first.
            await TestWire.SendAsync(channel, query.Request.Type, query.Request.Payload, token);
            try
            {
                await TestWire.ReadThroughAsync(channel, query.Row, token);
                rows.Disposed.ShouldBeFalse();
                transport.Writes.Count.ShouldBe(1);
            }
            finally { release.TrySetResult(); }
            var tail = await TestWire.ReadThroughAsync(channel, query.Last, token);

            // Assert
            tail.Count(frame => frame.Type == query.Row).ShouldBe(1);
            transport.Writes.Count.ShouldBe(2);
            rows.Disposed.ShouldBeTrue();
        });

    [Fact(DisplayName = "Cohesion Test [Database] - A failed early send joins the pending row before disposing the source")]
    public Task ExecuteAsync_FailedEarlySend_ShouldJoinAndDispose()
        => TestWire.RunBatchAsync(async (channel, session, transport, token) =>
        {
            // Arrange
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var rows = new WireRows(2, token, release.Task);
            var query = await TestWire.PrepareQueryAsync(session, rows, token);
            var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            transport.FailWrite = failed;

            // Act
            await TestWire.SendAsync(channel, query.Request.Type, query.Request.Payload, token);
            try { await failed.Task.WaitAsync(token); }
            finally { release.TrySetResult(); }

            // Assert: disposing an async iterator during MoveNextAsync would throw and
            // strand the iterator at its next yield without ever running its finally.
            (await channel.Reader.ReadFrameAsync(token)).ShouldBeNull();
            rows.Disposed.ShouldBeTrue();
            transport.Writes.Count.ShouldBe(1);
        });

    [Fact(DisplayName = "Cohesion Test [Database] - An error flushes its diagnostics and precedes any Ready frame")]
    public Task ExecuteAsync_FailedRequest_ShouldSendErrorImmediately()
        => TestWire.RunBatchAsync(async (channel, session, transport, token) =>
        {
            // Arrange
            var (request, errorType, ready) = TestWire.FailedRequest;

            // Act
            await TestWire.SendAsync(channel, request.Type, request.Payload, token);
            var frames = await TestWire.ReadThroughAsync(channel, errorType, token);
            int errorBytes = frames.Sum(frame => ProtocolFrameHeader.Size + frame.Payload.Length);

            // Assert
            if (ready)
            {
                var status = await TestWire.ReadAsync(channel, ProtocolMessageType.Ready, token);
                transport.Writes.ShouldBe([errorBytes, ProtocolFrameHeader.Size + status.Payload.Length]);
            }
            else { transport.Writes.ShouldBe([errorBytes]); }
        });
}

internal static partial class TestWire
{
    internal static async Task RunBatchAsync(Func<ProtocolChannel, DatabaseServerSession, BatchListener, CancellationToken, Task> test)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var listener = new BatchListener();
        await using var engine = await CreateBuilder().AddDatabase("app")
            .AddServer(options => options.Listener = listener).BuildAsync(token);
        var server = engine.Servers.Single();
        await server.StartAsync(token);
        await ConnectAsync(listener.Inner, "app", async channel =>
        {
            listener.Writes.Count.ShouldBe(2);
            listener.Writes.Clear();
            await test(channel, server.Sessions.Single(), listener, token);
        }, token);
    }
}

// Repeat a real row so every model exercises its own encoder without thousands of seed writes.
internal sealed class WireRows
{
    private readonly int _count;
    private readonly CancellationToken _token;
    private readonly Task? _secondRow;

    internal WireRows(int count, CancellationToken token, Task? secondRow = null)
    {
        _count = count;
        _token = token;
        _secondRow = secondRow;
    }

    internal bool Disposed { get; private set; }

    internal async IAsyncEnumerable<T> RepeatAsync<T>(IAsyncEnumerable<T> source)
    {
        try
        {
            await foreach (var item in source)
            {
                for (int i = 0; i < _count; i++)
                {
                    if (i == 1 && _secondRow is not null) { await _secondRow.WaitAsync(_token); }
                    yield return item;
                }
                yield break;
            }
        }
        finally { Disposed = true; }
    }
}

// An explicit flush after a stream write need not send bytes. Count only WriteAsync calls.
internal sealed class BatchListener : DuplexConnectionListener
{
    internal InMemoryConnectionListener Inner { get; } = new();
    internal List<int> Writes { get; } = [];
    internal TaskCompletionSource? FailWrite { get; set; }

    public override ListenerId Id => Inner.Id;
    public override EndPoint EndPoint => Inner.EndPoint;
    public override ConnectionCapabilities Capabilities => Inner.Capabilities;
    public override ValueTask BindAsync(CancellationToken cancellationToken = default) => Inner.BindAsync(cancellationToken);
    public override ValueTask DisposeAsync() => Inner.DisposeAsync();

    protected override async ValueTask<IDuplexConnection> AcceptCoreAsync(CancellationToken cancellationToken = default)
        => new Recorder(this, await Inner.AcceptAsync(cancellationToken));

    private sealed class Recorder : PipeWriter, IDuplexConnection
    {
        private readonly BatchListener _listener;
        private readonly IDuplexConnection _inner;

        internal Recorder(BatchListener listener, IDuplexConnection inner)
        {
            _listener = listener;
            _inner = inner;
        }

        public ConnectionId Id => _inner.Id;
        public ConnectionDirection Direction => _inner.Direction;
        public EndPoint? LocalEndPoint => _inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint => _inner.RemoteEndPoint;
        public ConnectionCapabilities Capabilities => _inner.Capabilities;
        public ConnectionState State => _inner.State;
        public IConnectionFeatureCollection Features => _inner.Features;
        public CancellationToken ConnectionClosed => _inner.ConnectionClosed;
        public PipeReader Input => _inner.Input;
        public PipeWriter Output => this;
        public void Abort(Exception? reason = null) => _inner.Abort(reason);
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
        public override void Advance(int bytes) => _inner.Output.Advance(bytes);
        public override Memory<byte> GetMemory(int sizeHint = 0) => _inner.Output.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => _inner.Output.GetSpan(sizeHint);
        public override void CancelPendingFlush() => _inner.Output.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => _inner.Output.Complete(exception);
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
            => _inner.Output.FlushAsync(cancellationToken);

        public override ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        {
            _listener.Writes.Add(source.Length);
            if (_listener.FailWrite?.TrySetResult() == true) { throw new IOException("Injected send failure."); }
            return _inner.Output.WriteAsync(source, cancellationToken);
        }
    }
}
