using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Client.Internal;

[global::System.Diagnostics.DebuggerDisplay("ClientFrameWriter")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Client.Internal.ClientFrameWriter.DebugView))]
internal sealed class ClientFrameWriter : ProtocolFrameWriter
{
    private readonly ProtocolFrameWriter _writer;
    private readonly bool _executeStatus;
    private readonly bool _secondaryStatus;

    internal bool RequiresTransactionStatus { get; private set; }

    // A write or a flush began and did not complete. This tells a failed write from an
    // IOException of the exchange's own work, such as a caller's source stream.
    internal bool HasUnfinishedWrite { get; private set; }

    internal void BeginExchange() => RequiresTransactionStatus = false;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClientFrameWriter"/> class.
    /// </summary>
    /// <param name="writer">The underlying protocol frame writer whose completed-pipe failures are translated.</param>
    /// <param name="family">The immutable family whose request identifiers are observed.</param>
    public ClientFrameWriter(ProtocolFrameWriter writer, ProtocolMessageFamily family)
    {
        _writer = writer;
        // The same identifiers have unrelated meanings on Blob and KeyValuePair endpoints.
        _secondaryStatus = family.Name is "Documents" or "Graph" or "Sql";
        _executeStatus = _secondaryStatus || family.ResetStatement is not null;
    }

    protected override async ValueTask WriteFrameCoreAsync(ProtocolFrame frame, CancellationToken cancellationToken)
    {
        try
        {
            HasUnfinishedWrite = true;
            await _writer.WriteFrameAsync(frame, cancellationToken).ConfigureAwait(false);
            HasUnfinishedWrite = false;
            // Execute (64) and CopyTo, ExecutePaths or Command (68) end in Ready.
            if ((_executeStatus && (byte)frame.Type == 64) || (_secondaryStatus && (byte)frame.Type == 68))
            {
                RequiresTransactionStatus = true;
            }
        }
        catch (InvalidOperationException exception)
        {
            throw new IOException(ErrorMessages.FrameWriterWriteFrameCoreAsyncIO, exception);
        }
    }

    protected override async ValueTask FlushCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            HasUnfinishedWrite = true;
            await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            HasUnfinishedWrite = false;
        }
        catch (InvalidOperationException exception)
        {
            throw new IOException(ErrorMessages.ClientFrameWriterFlushCoreAsyncIO, exception);
        }
    }

    protected override ValueTask DisposeAsyncCore() => _writer.DisposeAsync();

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Client.Internal.ClientFrameWriter value)
        {
            _ = value;
        }
    }
}
