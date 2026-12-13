using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Protocol;

namespace Assimalign.Cohesion.Database.Sql.Tests;

// Count frames at the real writer, independently of transport buffering. Optionally
// pause a flush until the COPY operation token cancels it.
internal sealed class SqlCopyTestWriter : ProtocolFrameWriter
{
    private readonly ProtocolFrameWriter _writer;
    private readonly int? _stopAfter;
    private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal SqlCopyTestWriter(SqlDatabaseServerSession session, int? stopAfter = null)
    {
        _stopAfter = stopAfter;
        _writer = Writer(session)!;
        Writer(session) = this;
    }

    internal int FramesWritten { get; private set; } = -1;
    internal long BytesWritten { get; private set; }
    internal Task Paused => _paused.Task;

    protected override async ValueTask WriteFrameCoreAsync(ProtocolFrame frame, CancellationToken cancellationToken)
    {
        await _writer.WriteFrameAsync(frame, cancellationToken);
        if (frame.Type == (ProtocolMessageType)SqlProtocolMessageType.CopyStart)
        {
            FramesWritten = 0;
            BytesWritten = 0;
        }
        if (frame.Type == (ProtocolMessageType)SqlProtocolMessageType.CopyData)
        {
            FramesWritten++;
            BytesWritten += frame.Payload.Length;
        }
    }

    protected override async ValueTask FlushCoreAsync(CancellationToken cancellationToken)
    {
        await _writer.FlushAsync(cancellationToken);
        if (FramesWritten == _stopAfter)
        {
            _paused.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_writer")]
    private static extern ref ProtocolFrameWriter? Writer(SqlDatabaseServerSession session);
}
