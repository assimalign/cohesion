using System;
using System.IO.Pipelines;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;

namespace Assimalign.Cohesion.Http.Connections.Tests.TestObjects;

/// <summary>
/// Holds the first explicit flush of bytes written after <see cref="HoldFlush"/> so a test can
/// disconnect during an interim response and choose whether pipe failure or cancellation wins.
/// </summary>
internal sealed class InterimFlushConnection : DuplexConnection
{
    private readonly IDuplexConnection _inner;
    private readonly InterimFlushWriter _writer;

    public InterimFlushConnection(IDuplexConnection inner)
    {
        _inner = inner;
        _writer = new InterimFlushWriter(inner.Output);
    }

    public Task FlushEntered => _writer.FlushEntered;

    /// <summary>
    /// Arms the hold for the next nonempty write.
    /// </summary>
    /// <param name="observeCancellation">Whether the held flush observes its cancellation token.</param>
    public void HoldFlush(bool observeCancellation) => _writer.HoldFlush(observeCancellation);

    /// <summary>
    /// Releases the held flush or disarms the hold if the write never started.
    /// </summary>
    /// <param name="failure">The failure to report to the waiting writer.</param>
    public void FailFlush(Exception failure) => _writer.FailFlush(failure);

    public override ConnectionId Id => _inner.Id;
    public override EndPoint? LocalEndPoint => _inner.LocalEndPoint;
    public override EndPoint? RemoteEndPoint => _inner.RemoteEndPoint;
    public override PipeReader Input => _inner.Input;
    public override PipeWriter Output => _writer;
    public override ConnectionDirection Direction => _inner.Direction;
    public override ConnectionCapabilities Capabilities => _inner.Capabilities;
    public override ConnectionState State => _inner.State;
    public override CancellationToken ConnectionClosed => _inner.ConnectionClosed;
    public override void Abort(Exception? reason = null) => _inner.Abort(reason);
    public override ValueTask DisposeAsync() => _inner.DisposeAsync();

    private sealed class InterimFlushWriter : PipeWriter
    {
        private readonly PipeWriter _inner;
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _armed;
        private bool _holdNextFlush;
        private bool _observeCancellation;

        public InterimFlushWriter(PipeWriter inner)
        {
            _inner = inner;
        }

        public Task FlushEntered => _entered.Task;

        /// <inheritdoc cref="InterimFlushConnection.HoldFlush"/>
        public void HoldFlush(bool observeCancellation)
        {
            _observeCancellation = observeCancellation;
            _armed = true;
        }

        /// <inheritdoc cref="InterimFlushConnection.FailFlush"/>
        public void FailFlush(Exception failure)
        {
            _armed = false;
            _release.TrySetException(failure);
        }

        /// <inheritdoc />
        public override ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        {
            // The inner write can wake SyncAsync with the PING ACK before it returns.
            // Decide whether to hold this write's flush before publishing its bytes.
            RecordWrite(source.Length);
            return _inner.WriteAsync(source, cancellationToken);
        }

        /// <inheritdoc />
        public override void Advance(int bytes)
        {
            RecordWrite(bytes);
            _inner.Advance(bytes);
        }

        private void RecordWrite(int bytes)
        {
            if (bytes > 0 && _armed)
            {
                _armed = false;
                _holdNextFlush = true;
            }
        }

        /// <inheritdoc />
        public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            if (_holdNextFlush)
            {
                _holdNextFlush = false;
                _entered.TrySetResult();
                await _release.Task.WaitAsync(_observeCancellation ? cancellationToken : CancellationToken.None).ConfigureAwait(false);
            }

            return await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        public override Memory<byte> GetMemory(int sizeHint = 0) => _inner.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => _inner.GetSpan(sizeHint);
        public override void CancelPendingFlush() => _inner.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => _inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => _inner.CompleteAsync(exception);
    }
}
