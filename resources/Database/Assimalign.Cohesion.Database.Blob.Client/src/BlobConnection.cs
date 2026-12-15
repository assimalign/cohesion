using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Blob.Client.Internal;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Protocol;

using Assimalign.Cohesion.Database.Blob.Protocol;

namespace Assimalign.Cohesion.Database.Blob.Client;

/// <summary>A leased connection bound to one Blob database, allowing one exchange at a time.</summary>
/// <remarks>
/// A download or listing holds the exchange until completion or disposal. Dispose returned streams
/// and enumerators before starting another operation. Disposing this connection cancels and waits
/// for its active exchange before returning the pool lease. Failed exchanges close the connection.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("BlobConnection {Database,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Blob.Client.BlobConnection.DebugView))]
public sealed class BlobConnection : IAsyncDisposable
{
    // The operation names the event source writes: the public members that run a transfer.
    private const string uploadOperation = "Upload";
    private const string downloadOperation = "Download";
    private const string deleteOperation = "Delete";
    private const string getPropertiesOperation = "GetProperties";
    private const string listOperation = "List";
    private const string listContainersOperation = "ListContainers";
    private const string getContainerStatisticsOperation = "GetContainerStatistics";

    private static readonly string _containerListCapability = BlobProtocol.Family.Capabilities
        .Single(capability => capability.MessageTypes.Contains((byte)BlobProtocolMessageType.ListContainers)).Name;
    private static readonly string _containerStatisticsCapability = BlobProtocol.Family.Capabilities
        .Single(capability => capability.MessageTypes.Contains((byte)BlobProtocolMessageType.GetContainerStatistics)).Name;

    private readonly DatabaseConnection _connection;
    // Diagnostics finish after a failed stream has returned its shared lease.
    private readonly string _database;
    private int _disposed;
    private int _returned;

    internal BlobConnection(DatabaseConnection connection)
    {
        _connection = connection;
        _database = connection.Database;
    }

    /// <summary>Gets the database selected at handshake.</summary>
    public string Database => _database;

    /// <summary>Gets whether the connection remains open and usable.</summary>
    public bool IsOpen => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _returned) == 0 && _connection.IsOpen;

    /// <summary>Streams content and waits for the server's atomic publication acknowledgement.</summary>
    /// <param name="container">The container within this connection's database.</param>
    /// <param name="name">The ordinal, case-sensitive blob name.</param>
    /// <param name="source">A readable stream, left open and read from its current position.</param>
    /// <param name="contentType">The declared media type, or an empty string when unspecified.</param>
    /// <param name="length">The exact remaining byte count, or -1 for an unknown length.</param>
    /// <param name="overwrite">Whether an existing blob may be replaced.</param>
    /// <param name="cancellationToken">Cancellation token for source reads and the entire wire exchange.</param>
    /// <returns>The committed content length.</returns>
    /// <exception cref="ArgumentNullException">The source is null.</exception>
    /// <exception cref="ArgumentException">The source is unreadable or the length is invalid.</exception>
    /// <exception cref="BlobClientException">The server rejects the write or the transfer fails.</exception>
    /// <exception cref="OperationCanceledException">The transfer is canceled; its connection is closed.</exception>
    /// <exception cref="InvalidOperationException">Another exchange is active.</exception>
    /// <exception cref="ObjectDisposedException">The connection is disposed or unusable.</exception>
    public ValueTask<long> UploadAsync(string container, string name, Stream source,
        string contentType = "application/octet-stream", long length = -1, bool overwrite = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead || length < -1)
        {
            throw new ArgumentException(ErrorMessages.BlobConnectionUploadAsyncArgument);
        }
        return ExecuteAsync<long>(uploadOperation, container, async (reader, writer, token) =>
        {
            await WriteAsync(writer, BlobProtocolMessageType.Write,
                new BlobWriteMessage(container, name, overwrite).Encode(), token).ConfigureAwait(false);
            long sent = await BlobProtocolTransfer.SendAsync(reader, writer, source,
                new BlobTransferStartMessage(length, contentType), token).ConfigureAwait(false);
            ProtocolFrame published = await ExpectAsync(reader, token).ConfigureAwait(false);
            if (published.Type != (ProtocolMessageType)BlobProtocolMessageType.TransferComplete ||
                BlobTransferCompleteMessage.Decode(published.Payload.Span).Length != sent)
            {
                throw new ProtocolException(ErrorMessages.BlobConnectionUploadAsyncProtocol);
            }
            return sent;
        }, cancellationToken);
    }

    /// <summary>Starts a download and returns a bounded, nonseekable readable stream.</summary>
    /// <param name="container">The container within this connection's database.</param>
    /// <param name="name">The ordinal, case-sensitive blob name.</param>
    /// <param name="cancellationToken">Cancellation token that remains active for the returned stream's lifetime.</param>
    /// <returns>A stream after its transfer metadata has been validated. The caller must dispose it.</returns>
    /// <exception cref="BlobClientException">The server rejects the read or the transfer fails before its metadata arrives.</exception>
    /// <exception cref="OperationCanceledException">The download is canceled.</exception>
    /// <exception cref="InvalidOperationException">Another exchange is active.</exception>
    /// <exception cref="ObjectDisposedException">The connection is disposed or unusable.</exception>
    /// <remarks>
    /// Later server errors, malformed completion, and truncation throw <see cref="BlobClientException"/>
    /// from stream reads; they never produce successful EOF. Both synchronous and asynchronous reads
    /// are supported. Canceling a ReadAsync token cancels the entire transfer. Early stream disposal
    /// aborts the exchange and closes the connection; fully verified downloads allow connection reuse.
    /// </remarks>
    public async ValueTask<Stream> DownloadAsync(string container, string name, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        long startTimestamp = BlobClientEventSource.Log.GetTimestamp();
        bool startWritten = BlobClientEventSource.Log.TransferStart(this, downloadOperation, container);

        // Until the stream opens, the transfer's end is written here, from the finally: a failure
        // (TransferFailed, then TransferStop with Error) or a cancellation. Once it opened, the
        // exchange's copy writes the end when it ends: a download stops when its last chunk is
        // verified, when its caller abandons the stream, or when it fails, not when this returns.
        bool opened = false;
        Exception? failure = null;
        try
        {
            try
            {
                Stream stream = await _connection.ExecuteStreamingAsync(
                    new BlobDownloadExchange(this, container, name, startWritten, startTimestamp), cancellationToken).ConfigureAwait(false);
                opened = true;
                return new BlobDownloadStream(stream);
            }
            catch (DatabaseClientException exception)
            {
                throw new BlobClientException(exception.Code, exception.Message, exception);
            }
        }
        catch (Exception exception) when (BlobClientEventSource.CaptureFailure(exception, out failure))
        {
            // Unreachable: the filter records the failure and declines it.
            throw;
        }
        finally
        {
            if (!opened)
            {
                BlobClientEventSource.Log.TransferEnded(this, downloadOperation, container, startWritten, failure, 0, startTimestamp);
            }
        }
    }

    /// <summary>Deletes a blob.</summary>
    /// <param name="container">The container within this connection's database.</param>
    /// <param name="name">The blob name.</param>
    /// <param name="cancellationToken">Cancellation token for the exchange.</param>
    /// <returns>True if a blob was deleted; false if it did not exist.</returns>
    /// <exception cref="BlobClientException">The server rejects the operation or the connection fails.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    /// <exception cref="InvalidOperationException">Another exchange is active.</exception>
    /// <exception cref="ObjectDisposedException">The connection is disposed or unusable.</exception>
    public ValueTask<bool> DeleteAsync(string container, string name, CancellationToken cancellationToken = default)
        => ExecuteAsync<bool>(deleteOperation, container, async (reader, writer, token) =>
        {
            await WriteAsync(writer, BlobProtocolMessageType.Delete,
                new BlobDeleteMessage(container, name).Encode(), token).ConfigureAwait(false);
            long count = await ReadCountAsync(reader, token).ConfigureAwait(false);
            if (count > 1)
            {
                throw new ProtocolException(ErrorMessages.BlobConnectionDeleteAsyncProtocol);
            }
            return count == 1;
        }, cancellationToken);

    /// <summary>Reads a blob's catalog metadata.</summary>
    /// <param name="container">The container within this connection's database.</param>
    /// <param name="name">The blob name.</param>
    /// <param name="cancellationToken">Cancellation token for the exchange.</param>
    /// <returns>The properties, or null if the blob does not exist.</returns>
    /// <exception cref="BlobClientException">The server rejects the operation or the connection fails.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    /// <exception cref="InvalidOperationException">Another exchange is active.</exception>
    /// <exception cref="ObjectDisposedException">The connection is disposed or unusable.</exception>
    public ValueTask<BlobProperties?> GetPropertiesAsync(string container, string name, CancellationToken cancellationToken = default)
        => ExecuteAsync<BlobProperties?>(getPropertiesOperation, container, async (reader, writer, token) =>
        {
            await WriteAsync(writer, BlobProtocolMessageType.GetProperties,
                new BlobGetPropertiesMessage(container, name).Encode(), token).ConfigureAwait(false);
            ProtocolFrame frame = await ExpectAsync(reader, token).ConfigureAwait(false);
            if (frame.Type == (ProtocolMessageType)BlobProtocolMessageType.OperationComplete &&
                BlobOperationCompleteMessage.Decode(frame.Payload.Span).Count == 0)
            {
                return null;
            }
            if (frame.Type != (ProtocolMessageType)BlobProtocolMessageType.Properties)
            {
                throw new ProtocolException(ErrorMessages.ConnectionGetPropertiesAsyncProtocol);
            }
            BlobProperties properties = BlobPropertiesMessage.Decode(frame.Payload.Span).Properties;
            if (properties.Name != name || await ReadCountAsync(reader, token).ConfigureAwait(false) != 1)
            {
                throw new ProtocolException(ErrorMessages.ConnectionGetPropertiesAsyncProtocol2);
            }
            return properties;
        }, cancellationToken);

    /// <summary>Enumerates blob metadata matching an ordinal prefix using bounded client buffering.</summary>
    /// <param name="container">The container within this connection's database.</param>
    /// <param name="prefix">An ordinal prefix, or null to list all blobs.</param>
    /// <param name="cancellationToken">Cancellation token for enumeration and the exchange.</param>
    /// <returns>The matching metadata. Enumeration owns the exchange until completed or disposed.</returns>
    /// <exception cref="BlobClientException">The server rejects the operation or the connection fails.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    /// <exception cref="InvalidOperationException">Another exchange is active.</exception>
    /// <exception cref="ObjectDisposedException">The connection is disposed or unusable.</exception>
    public async IAsyncEnumerable<BlobProperties> GetBlobsAsync(string container, string? prefix = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        prefix ??= string.Empty;
        await foreach (var item in ListAsync(listOperation, container,
            () => new ProtocolFrame((ProtocolMessageType)BlobProtocolMessageType.List, new BlobListMessage(container, prefix).Encode()),
            BlobProtocolMessageType.Properties, payload =>
            {
                BlobProperties properties = BlobPropertiesMessage.Decode(payload.Span).Properties;
                if (!properties.Name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    throw new ProtocolException(ErrorMessages.BlobConnectionListCoreAsyncProtocol3);
                }
                return properties;
            }, cancellationToken).ConfigureAwait(false))
        {
            yield return item;
        }
    }

    /// <summary>
    /// Enumerates the containers of the connection's database in ordinal name order, using the server session's snapshot.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for enumeration and the exchange.</param>
    /// <returns>The name and ownership of each container. Enumeration owns the exchange until completion or disposal.</returns>
    /// <exception cref="BlobClientException">The server lacks container listing support, rejects the operation, or the exchange fails.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    /// <exception cref="InvalidOperationException">Another exchange is active.</exception>
    /// <exception cref="ObjectDisposedException">The connection is disposed or unusable.</exception>
    /// <remarks>
    /// Early disposal aborts an unfinished exchange and closes its connection. If the server lacks
    /// the listing capability, the call fails locally with <see cref="BlobClientException.IsCapabilityMissing"/>
    /// set to true and the connection stays usable.
    /// </remarks>
    public IAsyncEnumerable<BlobContainerProperties> GetContainersAsync(CancellationToken cancellationToken = default)
        => ListAsync(listContainersOperation, string.Empty,
            static () => new ProtocolFrame((ProtocolMessageType)BlobProtocolMessageType.ListContainers, new BlobListContainersMessage().Encode()),
            BlobProtocolMessageType.ContainerProperties, static payload => BlobContainerPropertiesMessage.Decode(payload.Span).Properties,
            cancellationToken);

    /// <summary>
    /// Reads aggregate statistics for one container using the server session's snapshot.
    /// </summary>
    /// <param name="container">The ordinal, case-sensitive container name within this connection's database.</param>
    /// <param name="cancellationToken">Cancellation token for the exchange.</param>
    /// <returns>The blob count, total content bytes, and latest modification time of the visible blobs.</returns>
    /// <exception cref="BlobClientException">The server lacks support, rejects the operation, or the exchange fails.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    /// <exception cref="InvalidOperationException">Another exchange is active.</exception>
    /// <exception cref="ObjectDisposedException">The connection is disposed or unusable.</exception>
    /// <remarks>
    /// The request walks catalog metadata. If the server lacks the capability, the client refuses
    /// locally with <see cref="BlobClientException.IsCapabilityMissing"/> set to true and the connection stays usable.
    /// </remarks>
    public ValueTask<BlobContainerStatistics> GetContainerStatisticsAsync(string container, CancellationToken cancellationToken = default)
        => ExecuteAsync<BlobContainerStatistics>(getContainerStatisticsOperation, container, async (reader, writer, token) =>
        {
            await WriteAsync(writer, BlobProtocolMessageType.GetContainerStatistics,
                new BlobGetContainerStatisticsMessage(container).Encode(), token).ConfigureAwait(false);
            ProtocolFrame frame = await ExpectAsync(reader, token).ConfigureAwait(false);
            if (frame.Type != (ProtocolMessageType)BlobProtocolMessageType.ContainerStatistics)
            {
                throw new ProtocolException(ErrorMessages.ContainerStatisticsExpected);
            }

            BlobContainerStatistics statistics = BlobContainerStatisticsMessage.Decode(frame.Payload.Span).Statistics;
            if (await ReadCountAsync(reader, token).ConfigureAwait(false) != 1)
            {
                throw new ProtocolException(ErrorMessages.ContainerStatisticsCountInvalid);
            }
            return statistics;
        }, cancellationToken);

    private async IAsyncEnumerable<T> ListAsync<T>(string operation, string container, Func<ProtocolFrame> createRequest,
        BlobProtocolMessageType rowType, Func<ReadOnlyMemory<byte>, T> decodeRow, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        EnsureOpen();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var items = Channel.CreateBounded<T>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        Task worker = ListCoreAsync(items.Writer, operation, container, createRequest, rowType, decodeRow, lifetime.Token);
        bool workerAwaited = false;
        try
        {
            while (await items.Reader.WaitToReadAsync(lifetime.Token).ConfigureAwait(false))
            {
                while (items.Reader.TryRead(out T? item))
                {
                    yield return item;
                }
            }
            // Completion is separate from the bounded queue so readers get the original
            // BlobClientException, never a ChannelClosedException around it.
            workerAwaited = true;
            await worker.ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            try { await worker.ConfigureAwait(false); }
            catch (Exception exception)
            {
                // The primary enumeration failure has already surfaced, or the cancellation above
                // ended the worker. A failure the consumer never saw is written to the event source.
                if (!workerAwaited && exception is not OperationCanceledException)
                {
                    BlobClientEventSource.Log.ListCleanupFailed(this, container, exception);
                }
            }
        }
    }

    /// <summary>
    /// Returns the pool lease, after canceling and joining an active exchange. Idempotent.
    /// </summary>
    /// <returns>A task that completes when the lease is returned.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await ReturnAsync().ConfigureAwait(false);
        }
    }

    private async Task ListCoreAsync<T>(ChannelWriter<T> items, string operation, string container, Func<ProtocolFrame> createRequest,
        BlobProtocolMessageType rowType, Func<ReadOnlyMemory<byte>, T> decodeRow, CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteCoreAsync<long>(operation, container, async (reader, writer, token) =>
            {
                await WriteAsync(writer, createRequest(), token).ConfigureAwait(false);
                long count = 0;
                while (true)
                {
                    ProtocolFrame frame = await ExpectAsync(reader, token).ConfigureAwait(false);
                    if (frame.Type == (ProtocolMessageType)BlobProtocolMessageType.OperationComplete)
                    {
                        if (BlobOperationCompleteMessage.Decode(frame.Payload.Span).Count != count)
                        {
                            throw new ProtocolException(ErrorMessages.BlobConnectionListCoreAsyncProtocol);
                        }
                        return count;
                    }
                    if (frame.Type != (ProtocolMessageType)rowType)
                    {
                        throw new ProtocolException(ErrorMessages.BlobConnectionListCoreAsyncProtocol2);
                    }
                    await items.WriteAsync(decodeRow(frame.Payload), token).ConfigureAwait(false);
                    count = checked(count + 1);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            items.TryComplete();
        }
    }

    private ValueTask<TResult> ExecuteAsync<TResult>(string operation, string container,
        Func<ProtocolFrameReader, ProtocolFrameWriter, CancellationToken, ValueTask<TResult>> action,
        CancellationToken cancellationToken)
    {
        EnsureOpen();
        return ExecuteCoreAsync(operation, container, action, cancellationToken);
    }

    private async ValueTask<TResult> ExecuteCoreAsync<TResult>(string operation, string container,
        Func<ProtocolFrameReader, ProtocolFrameWriter, CancellationToken, ValueTask<TResult>> action,
        CancellationToken cancellationToken)
    {
        long startTimestamp = BlobClientEventSource.Log.GetTimestamp();
        bool startWritten = BlobClientEventSource.Log.TransferStart(this, operation, container);

        // The transfer's end is written on every path, from the finally: TransferFailed and then
        // TransferStop(Error) for a failure, TransferStop(Cancelled) for a cancellation, which is
        // also how a listing ends when its consumer stops reading early.
        long bytes = 0;
        Exception? failure = null;
        try
        {
            string? capabilityError = operation switch
            {
                listContainersOperation when !_connection.Capabilities.Contains(_containerListCapability)
                    => ErrorMessages.ContainerListingCapabilityRequired,
                getContainerStatisticsOperation when !_connection.Capabilities.Contains(_containerStatisticsCapability)
                    => ErrorMessages.ContainerStatisticsCapabilityRequired,
                _ => null,
            };
            if (capabilityError is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new BlobClientException(ProtocolErrorCode.ExecutionFailure, capabilityError) { IsCapabilityMissing = true };
            }

            try
            {
                TResult result = await _connection.ExecuteAsync(new BlobExchange<TResult>(action), cancellationToken).ConfigureAwait(false);
                bytes = TransferredBytes(operation, result);
                return result;
            }
            catch (DatabaseClientException exception)
            {
                if (!_connection.IsOpen)
                {
                    await ReturnAsync().ConfigureAwait(false);
                }
                throw new BlobClientException(exception.Code, exception.Message, exception);
            }
            catch
            {
                // The shared client invalidates the incomplete exchange before returning here.
                // Return it immediately so cancellation also disconnects the server and aborts its write.
                if (!_connection.IsOpen)
                {
                    await ReturnAsync().ConfigureAwait(false);
                }
                throw;
            }
        }
        catch (Exception exception) when (BlobClientEventSource.CaptureFailure(exception, out failure))
        {
            // Unreachable: the filter records the failure and declines it.
            throw;
        }
        finally
        {
            BlobClientEventSource.Log.TransferEnded(this, operation, container, startWritten, failure, bytes, startTimestamp);
        }
    }

    /// <summary>
    /// The content bytes a transfer moved, for its stop event: an upload's result is the length it
    /// sent; the metadata operations move no content. It reads the result without boxing it, so the
    /// call costs nothing while nobody listens, at every JIT tier.
    /// </summary>
    private static long TransferredBytes<TResult>(string operation, TResult result)
        => ReferenceEquals(operation, uploadOperation) && typeof(TResult) == typeof(long)
            ? Unsafe.As<TResult, long>(ref result)
            : 0;

    private void EnsureOpen()
        => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0 ||
            Volatile.Read(ref _returned) != 0 || !_connection.IsOpen, this);

    private async ValueTask ReturnAsync()
    {
        if (Interlocked.Exchange(ref _returned, 1) == 0)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async ValueTask<long> ReadCountAsync(ProtocolFrameReader reader, CancellationToken token)
    {
        ProtocolFrame frame = await ExpectAsync(reader, token).ConfigureAwait(false);
        if (frame.Type != (ProtocolMessageType)BlobProtocolMessageType.OperationComplete)
        {
            throw new ProtocolException(ErrorMessages.BlobConnectionReadCountAsyncProtocol);
        }
        return BlobOperationCompleteMessage.Decode(frame.Payload.Span).Count;
    }

    private static async ValueTask<ProtocolFrame> ExpectAsync(ProtocolFrameReader reader, CancellationToken token)
        => await reader.ReadFrameAsync(token).ConfigureAwait(false)
            ?? throw new ProtocolException(ErrorMessages.BlobConnectionExpectAsyncProtocol);

    private static ValueTask WriteAsync(ProtocolFrameWriter writer, BlobProtocolMessageType type,
        ReadOnlyMemory<byte> payload, CancellationToken token)
        => WriteAsync(writer, new ProtocolFrame((ProtocolMessageType)type, payload), token);

    private static async ValueTask WriteAsync(ProtocolFrameWriter writer, ProtocolFrame frame, CancellationToken token)
    {
        await writer.WriteFrameAsync(frame, token).ConfigureAwait(false);
        await writer.FlushAsync(token).ConfigureAwait(false);
    }

    // Never certifies a failed response complete: a transfer can leave unread frames even when its
    // error code is ExecutionFailure, so every Blob failure discards the connection.
    [global::System.Diagnostics.DebuggerDisplay("BlobExchange")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Blob.Client.BlobConnection.BlobExchange<>.DebugView))]
    private sealed class BlobExchange<TResult> : DatabaseProtocolExchange<TResult>
    {
        private readonly Func<ProtocolFrameReader, ProtocolFrameWriter, CancellationToken, ValueTask<TResult>> _action;

        /// <summary>
        /// Initializes a new instance of the <see cref="BlobExchange{TResult}"/> class.
        /// </summary>
        /// <param name="action">The Blob exchange body to run over the error-normalizing reader and writer.</param>
        public BlobExchange(
            Func<ProtocolFrameReader, ProtocolFrameWriter, CancellationToken, ValueTask<TResult>> action)
            : base(BlobProtocol.Family)
        {
            _action = action;
        }

        protected override ValueTask<TResult> ExecuteCoreAsync(ProtocolFrameReader reader, ProtocolFrameWriter writer,
            CancellationToken cancellationToken)
            => _action(new BlobErrorReader(reader), new BlobFrameWriter(writer), cancellationToken);

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Blob.Client.BlobConnection.BlobExchange<TResult> value)
            {
                _ = value;
            }
        }
    }

    [global::System.Diagnostics.DebuggerDisplay("BlobErrorReader")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Blob.Client.BlobConnection.BlobErrorReader.DebugView))]
    private sealed class BlobErrorReader : ProtocolFrameReader
    {
        private readonly ProtocolFrameReader _reader;

        /// <summary>
        /// Initializes a new instance of the <see cref="BlobErrorReader"/> class.
        /// </summary>
        /// <param name="reader">The shared frame reader whose error frames and transport failures are normalized.</param>
        public BlobErrorReader(ProtocolFrameReader reader)
        {
            _reader = reader;
        }

        protected override async ValueTask<ProtocolFrame?> ReadFrameCoreAsync(CancellationToken cancellationToken)
        {
            ProtocolFrame? frame;
            try
            {
                frame = await _reader.ReadFrameAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                // Retain Blob's existing transport diagnostics for materialized operations and
                // uploads. Normalize only frame I/O, never exceptions from caller-owned streams.
                throw new DatabaseClientException(ProtocolErrorCode.Internal,
                    ErrorMessages.ReadFrameCoreAsyncDatabaseClient, exception);
            }
            if (frame is { Type: ProtocolMessageType.Error } errorFrame)
            {
                ProtocolErrorMessage error = ProtocolErrorMessage.Decode(errorFrame.Payload.Span);
                // BlobProtocolTransfer otherwise flattens shared errors into ProtocolException.
                // Preserve diagnostics; shared exchange completion alone determines pool health.
                throw new DatabaseClientException(error.Code, error.Message);
            }
            return frame;
        }

        // The pooled connection owns the shared reader, so the base's no-op DisposeAsyncCore stays.

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Blob.Client.BlobConnection.BlobErrorReader value)
            {
                _ = value;
            }
        }
    }

    [global::System.Diagnostics.DebuggerDisplay("BlobFrameWriter")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Blob.Client.BlobConnection.BlobFrameWriter.DebugView))]
    private sealed class BlobFrameWriter : ProtocolFrameWriter
    {
        private readonly ProtocolFrameWriter _writer;

        /// <summary>
        /// Initializes a new instance of the <see cref="BlobFrameWriter"/> class.
        /// </summary>
        /// <param name="writer">The shared frame writer whose transport failures are normalized.</param>
        public BlobFrameWriter(ProtocolFrameWriter writer)
        {
            _writer = writer;
        }

        protected override async ValueTask WriteFrameCoreAsync(ProtocolFrame frame, CancellationToken cancellationToken)
        {
            try
            {
                await _writer.WriteFrameAsync(frame, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                throw new DatabaseClientException(ProtocolErrorCode.Internal,
                    ErrorMessages.WriteFrameCoreAsyncDatabaseClient, exception);
            }
        }

        protected override async ValueTask FlushCoreAsync(CancellationToken cancellationToken)
        {
            try
            {
                await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                throw new DatabaseClientException(ProtocolErrorCode.Internal,
                    ErrorMessages.WriterFlushCoreAsyncDatabaseClient, exception);
            }
        }

        // The pooled connection owns the shared writer, so the base's no-op DisposeAsyncCore stays.

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Blob.Client.BlobConnection.BlobFrameWriter value)
            {
                _ = value;
            }
        }
    }

    [global::System.Diagnostics.DebuggerDisplay("BlobDownloadExchange")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Blob.Client.BlobConnection.BlobDownloadExchange.DebugView))]
    private sealed class BlobDownloadExchange : DatabaseStreamingExchange
    {
        private readonly BlobConnection _owner;
        private readonly string _container;
        private readonly string _name;
        private readonly bool _startWritten;
        private readonly long _startTimestamp;
        private BlobTransferStartMessage? _metadata;

        /// <summary>
        /// Initializes a new instance of the <see cref="BlobDownloadExchange"/> class.
        /// </summary>
        /// <param name="owner">The connection that runs the download, for its transfer events.</param>
        /// <param name="container">The container that holds the Blob to download.</param>
        /// <param name="name">The name of the Blob to download.</param>
        /// <param name="startWritten">Whether the download's <c>TransferStart</c> was written, so its end writes the stop.</param>
        /// <param name="startTimestamp">The timestamp the event source took when the download started, or zero.</param>
        public BlobDownloadExchange(BlobConnection owner, string container, string name, bool startWritten, long startTimestamp)
            : base(BlobProtocol.Family)
        {
            _owner = owner;
            _container = container;
            _name = name;
            _startWritten = startWritten;
            _startTimestamp = startTimestamp;
        }

        protected override async ValueTask OpenCoreAsync(ProtocolFrameReader reader, ProtocolFrameWriter writer,
            CancellationToken cancellationToken)
        {
            await WriteAsync(writer, BlobProtocolMessageType.Read,
                new BlobReadMessage(_container, _name).Encode(), cancellationToken).ConfigureAwait(false);
            ProtocolFrame start = await ExpectAsync(new BlobErrorReader(reader), cancellationToken).ConfigureAwait(false);
            if (start.Type != (ProtocolMessageType)BlobProtocolMessageType.TransferStart)
            {
                throw new ProtocolException(ErrorMessages.DownloadExchangeOpenCoreAsyncProtocol);
            }
            _metadata = BlobTransferStartMessage.Decode(start.Payload.Span);
        }

        protected override async ValueTask CopyToCoreAsync(ProtocolFrameReader reader, ProtocolFrameWriter writer,
            Stream destination, CancellationToken cancellationToken)
        {
            // The download's end is written on every path of its copy, from the finally, once the
            // receive unwound: TransferStop(Success) with the bytes received; TransferFailed and
            // then TransferStop(Error) for a failure; TransferStop(Cancelled) for a cancellation,
            // which is also how a stream its caller disposed early ends. The failure propagates
            // unchanged, and the stream's reader observes it.
            long bytes = 0;
            Exception? failure = null;
            try
            {
                BlobTransferStartMessage received = await BlobProtocolTransfer.ReceiveAsync(new BlobErrorReader(reader), writer, destination,
                    _metadata ?? throw new InvalidOperationException(ErrorMessages.ExchangeCopyToCoreAsyncFailure),
                    cancellationToken).ConfigureAwait(false);
                bytes = received.Length;
            }
            catch (Exception exception) when (BlobClientEventSource.CaptureFailure(exception, out failure))
            {
                // Unreachable: the filter records the failure and declines it.
                throw;
            }
            finally
            {
                BlobClientEventSource.Log.TransferEnded(_owner, downloadOperation, _container, _startWritten, failure, failure is null ? null : CopyFailureCode(failure), bytes, _startTimestamp);
            }
        }

        /// <summary>
        /// The code the shared client gives a failure of the download after its stream opened: its
        /// own for a coded failure, a protocol violation for malformed frames, and an internal
        /// failure otherwise.
        /// </summary>
        private static ProtocolErrorCode CopyFailureCode(Exception exception) => exception switch
        {
            DatabaseClientException coded => coded.Code,
            ProtocolException => ProtocolErrorCode.ProtocolViolation,
            _ => ProtocolErrorCode.Internal,
        };

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Blob.Client.BlobConnection.BlobDownloadExchange value)
            {
                _ = value;
            }
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Blob.Client.BlobConnection _target;

        public DebugView(global::Assimalign.Cohesion.Database.Blob.Client.BlobConnection value)
        {
            _target = value;
        }

        public string Database => _target.Database;
    }
}
