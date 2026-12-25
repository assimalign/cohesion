using System;
using System.IO.Pipelines;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;

namespace Assimalign.Cohesion.Database.Client.Tests;

/// <summary>
/// Delivers the request, then fails its explicit flush once the peer's reply and EOF are in the pipe.
/// The input stays readable after the transport reports an abort.
/// </summary>
internal sealed class FailingFlushConnection : PipeWriter, IDuplexConnection
{
    private readonly IDuplexConnection _inner;
    private readonly Task _reply;
    private int _remaining;

    internal FailingFlushConnection(IDuplexConnection inner, int flush, Task reply)
    {
        _inner = inner;
        _remaining = flush;
        _reply = reply;
    }

    internal ObjectDisposedException Failure { get; } = new(nameof(FailingFlushConnection));

    public PipeReader Input => _inner.Input;
    public PipeWriter Output => this;
    public ConnectionId Id => _inner.Id;
    public EndPoint? LocalEndPoint => _inner.LocalEndPoint;
    public EndPoint? RemoteEndPoint => _inner.RemoteEndPoint;
    public ConnectionDirection Direction => _inner.Direction;
    public ConnectionCapabilities Capabilities => _inner.Capabilities;
    public ConnectionState State => _remaining == 0 ? ConnectionState.Aborted : _inner.State;
    public IConnectionFeatureCollection Features => _inner.Features;
    public CancellationToken ConnectionClosed => _inner.ConnectionClosed;

    public void Abort(Exception? reason = null) => _inner.Abort(reason);
    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    public override void Advance(int bytes) => _inner.Output.Advance(bytes);
    public override void CancelPendingFlush() => _inner.Output.CancelPendingFlush();
    public override void Complete(Exception? exception = null) => _inner.Output.Complete(exception);
    public override Memory<byte> GetMemory(int sizeHint = 0) => _inner.Output.GetMemory(sizeHint);
    public override Span<byte> GetSpan(int sizeHint = 0) => _inner.Output.GetSpan(sizeHint);

    public override ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        => _inner.Output.WriteAsync(source, cancellationToken);

    public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        if (_remaining > 1)
        {
            _remaining--;
            return await _inner.Output.FlushAsync(cancellationToken);
        }

        await _reply.WaitAsync(cancellationToken);
        _remaining = 0;
        throw Failure;
    }
}
