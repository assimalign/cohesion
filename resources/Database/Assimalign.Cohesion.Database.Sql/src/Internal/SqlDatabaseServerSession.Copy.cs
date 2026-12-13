using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlDatabaseServerSession
{
    private const int copyWindow = 8;
    private static readonly TimeSpan _copyWindowTimeout = TimeSpan.FromSeconds(30);

    // Only a full COPY window uses this clock. Tests advance one session independently.
    internal TimeProvider CopyTimeProvider { get; set; } = TimeProvider.System;

    // The final acknowledgment can cross CopyComplete or a statement error on the wire.
    // Client writes are ordered, so this allowance expires at the next inbound frame.
    private long _lateCopyAcknowledgment;

    private static string InvalidAcknowledgmentMessage => string.Format(CultureInfo.CurrentCulture,
        ErrorMessages.ServerSessionExecuteAsyncValueTask, "CS07002", ErrorMessages.CopyAcknowledgmentInvalid);

    private void AcceptLateCopyAcknowledgment(ProtocolFrame frame)
    {
        if (_lateCopyAcknowledgment == 0 || DecodeAcknowledgment(frame) != _lateCopyAcknowledgment)
        {
            throw new ProtocolException(InvalidAcknowledgmentMessage);
        }
        _lateCopyAcknowledgment = 0;
    }

    private static long DecodeAcknowledgment(ProtocolFrame frame)
    {
        if (frame.Type != (ProtocolMessageType)SqlProtocolMessageType.CopyAcknowledged)
        {
            throw new ProtocolException(InvalidAcknowledgmentMessage);
        }
        try { return ProtocolCopyAcknowledgedMessage.Decode(frame.Payload.Span).FrameCount; }
        catch (ProtocolException exception)
        {
            throw new ProtocolException(InvalidAcknowledgmentMessage, exception);
        }
    }

    private async Task CopyToAsync(ProtocolFrame frame, CancellationToken cancellationToken)
    {
        CopyFrameStream? sink = null;
        try
        {
            if (!_channel!.Capabilities.Contains(SqlProtocol.OutboundWindow.Name))
            {
                throw new SqlExecutionException("CS05096", ErrorMessages.CopyStreamRequired);
            }
            var request = ProtocolCopyToMessage.Decode(frame.Payload.Span);
            if (string.IsNullOrWhiteSpace(request.Statement))
            {
                throw new DatabaseParseException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ExecuteStatementCoreAsyncFailure, "CS00003", ErrorMessages.CopyStatementMissing),
                    [new Diagnostic { Code = "CS00003", Message = ErrorMessages.CopyStatementMissing, Severity = DiagnosticSeverity.Error }]);
            }
            sink = new CopyFrameStream(this);
            long rows = await _databaseSession!.CopyToAsync(request.Statement, sink, cancellationToken).ConfigureAwait(false);
            await sink.StartAsync(cancellationToken).ConfigureAwait(false);
            await WriteFrameAsync((ProtocolMessageType)SqlProtocolMessageType.CopyComplete,
                new ProtocolCopyCompleteMessage(rows, sink.ByteCount).Encode(), cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            // EOF at the acknowledgment frame boundary is a normal peer half-close.
            // CopyToAsync has already released its snapshot and session hold.
            _closeReason = Volatile.Read(ref _abortRequested) == 0
                ? SqlDatabaseEventSource.CloseReason.PeerClosed : SqlDatabaseEventSource.CloseReason.Cancelled;
            return;
        }
        catch (OperationCanceledException) when (_connection.ConnectionClosed.IsCancellationRequested && Volatile.Read(ref _abortRequested) == 0)
        {
            // TCP can publish its receive EOF through ConnectionClosed before the frame
            // reader resumes. That is the same peer close, not a server cancellation.
            _closeReason = SqlDatabaseEventSource.CloseReason.PeerClosed;
            return;
        }
        catch (DatabaseParseException exception)
        {
            await WriteDiagnosticsAsync(PrepareDiagnostics(exception.Diagnostics), cancellationToken).ConfigureAwait(false);
            await WriteErrorAsync(ProtocolErrorCode.ParseFailure, exception.Message, cancellationToken).ConfigureAwait(false);
        }
        catch (DatabaseException exception)
        {
            await WriteResultFailureAsync(exception, cancellationToken).ConfigureAwait(false);
        }

        _lateCopyAcknowledgment = sink?.LateAcknowledgment ?? 0;
    }

    [System.Diagnostics.DebuggerDisplay("CopyFrameStream")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(CopyFrameStream.DebugView))]
    private sealed class CopyFrameStream : Stream
    {
        private readonly SqlDatabaseServerSession _owner;
        private bool _started;
        private long _acknowledged;
        private long FramesSent { get; set; }
        internal CopyFrameStream(SqlDatabaseServerSession owner) { _owner = owner; }
        internal long ByteCount { get; private set; }
        internal long LateAcknowledgment => FramesSent > _acknowledged && FramesSent % copyWindow == 0 ? FramesSent : 0;
        internal async ValueTask StartAsync(CancellationToken cancellationToken)
        {
            if (_started) { return; }
            await _owner.WriteFrameAsync((ProtocolMessageType)SqlProtocolMessageType.CopyStart,
                new ProtocolCopyStartMessage(copyWindow).Encode(), cancellationToken).ConfigureAwait(false);
            _started = true;
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await StartAsync(cancellationToken).ConfigureAwait(false);
            while (!buffer.IsEmpty)
            {
                // Acquire credit before the next data frame. Even a completely full
                // final window must be free to send CopyComplete without another read.
                if (FramesSent - _acknowledged == copyWindow)
                {
                    await WaitForCreditAsync(cancellationToken).ConfigureAwait(false);
                }
                int length = Math.Min(buffer.Length, ProtocolCopyCompleteMessage.MaximumChunkLength);
                await _owner.WriteFrameAsync((ProtocolMessageType)SqlProtocolMessageType.CopyData, buffer[..length], cancellationToken).ConfigureAwait(false);
                FramesSent++;
                ByteCount = checked(ByteCount + length);
                buffer = buffer[length..];
            }
        }

        private async ValueTask WaitForCreditAsync(CancellationToken cancellationToken)
        {
            // ReadyLoop is awaiting this COPY. No competing reader or detached
            // timeout task can consume a later request. Duplicates buy no more time.
            using var deadline = new CancellationTokenSource(_copyWindowTimeout, _owner.CopyTimeProvider);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            try
            {
                do
                {
                    wait.Token.ThrowIfCancellationRequested();
                    var frame = await _owner._reader!.ReadFrameAsync(wait.Token).ConfigureAwait(false);
                    if (frame is null) { throw new EndOfStreamException(); }
                    long count = DecodeAcknowledgment(frame.Value);
                    if (count < _acknowledged || count > FramesSent)
                    {
                        throw new ProtocolException(InvalidAcknowledgmentMessage);
                    }
                    _acknowledged = count;
                }
                while (FramesSent - _acknowledged == copyWindow);
            }
            catch (OperationCanceledException exception) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // A timed-out read may have consumed part of a frame. Terminate
                // after the engine unwinds the export, never resume at that offset.
                throw new ProtocolException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ServerSessionExecuteAsyncValueTask, "CS07001", ErrorMessages.CopyWindowExpired), exception);
            }
        }

        private sealed class DebugView
        {
            public DebugView(CopyFrameStream value) { _ = value; }
        }
    }
}
