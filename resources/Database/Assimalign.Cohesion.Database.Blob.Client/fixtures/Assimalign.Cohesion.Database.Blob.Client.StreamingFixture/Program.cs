using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Client;

using Assimalign.Cohesion.Database.Blob.Protocol;

namespace Assimalign.Cohesion.Database.Blob.Client.StreamingFixture;

internal static class Program
{
    private const long blobLength = 256L * 1024 * 1024 + 123;
    private const long maximumHeap = 64L * 1024 * 1024;

    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 2 && args[0] == "crash-writer")
            {
                using var crashTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
                await CrashWriterAsync(args[1], crashTimeout.Token);
                return 2;
            }
            if (args.Length != 1)
            {
                throw new ArgumentException("Expected one database root path.");
            }
            long available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (available <= 0 || available > maximumHeap || blobLength < available * 4)
            {
                throw new InvalidOperationException($"The wire fixture needs a heap at most 64 MiB and a blob at least four times larger: heap={available}, blob={blobLength}.");
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
            CancellationToken token = timeout.Token;
            var builder = BlobDatabaseEngine.CreateBuilder("bounded-heap-blob-wire");
            builder.Options.RootPath = args[0];
            builder.Options.CheckpointInterval = TimeSpan.FromHours(1);
            builder.Options.PageWriteBackInterval = TimeSpan.FromHours(1);
            builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
            builder.Options.PageWriteBackBatchSize = 4096;
            builder.AddDatabase("large", database => database.AddContainer("objects"));
            await using var engine = await builder.BuildAsync(token);

            await using var listener = new InMemoryConnectionListener();
            await using var server = BlobDatabaseServer.Create(engine, new BlobDatabaseServerOptions { Listener = listener });
            await server.StartAsync(token);
            await using var client = BlobClient.Create(new BlobClientOptions
            {
                Settings = new DatabaseConnectionSettings { Database = "large", EndPoint = listener.EndPoint, MaxPoolSize = 1 },
                ConnectionFactory = listener.CreateFactory()
            });
            await using var connection = await client.ConnectAsync(token);
            int containers = 0;
            await foreach (var row in connection.GetContainersAsync(token))
            {
                if (row.Name != "objects" || row.Owner != "Schema" || row.OwningSchema != "large")
                {
                    throw new InvalidDataException("The wire listing returned unexpected container ownership.");
                }
                containers++;
            }
            if (containers != 1)
            {
                throw new InvalidDataException("The wire listing did not return exactly one declared container.");
            }

            // The expected digest is generated independently of the transfer.
            // Both loops have one small buffer and no backing payload array/file.
            string expectedDigest = ExpectedDigest();
            using var source = new PatternStream();
            long sent = await connection.UploadAsync("objects", "payload", source, "application/test-pattern",
                length: blobLength, cancellationToken: token);
            if (sent != blobLength || source.LargestReadRequest > BlobProtocol.MaxChunkLength)
            {
                throw new InvalidDataException("Upload did not preserve the length or bounded source read size.");
            }
            var properties = await connection.GetPropertiesAsync("objects", "payload", token);
            if (properties is not { } blob || blob.Length != blobLength || blob.ContentType != "application/test-pattern")
            {
                throw new InvalidDataException("Committed wire metadata differs from the uploaded object.");
            }
            var statistics = await connection.GetContainerStatisticsAsync("objects", token);
            if (statistics.BlobCount != 1 || statistics.TotalBytes != blobLength || statistics.LastModified != blob.ModifiedAt)
            {
                throw new InvalidDataException("Wire container statistics differ from the committed object metadata.");
            }
            await using var download = await connection.DownloadAsync("objects", "payload", token);
            var buffer = new byte[64 * 1024];
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            int count;
            while ((count = await download.ReadAsync(buffer, token)) != 0)
            {
                hash.AppendData(buffer.AsSpan(0, count));
                received += count;
            }
            string digest = Convert.ToHexString(hash.GetHashAndReset());
            if (received != blobLength || digest != expectedDigest)
            {
                throw new InvalidDataException($"Wire content changed: received={received}, digest={digest}, expected={expectedDigest}.");
            }
            if (engine.State != EngineState.Running)
            {
                throw new InvalidOperationException("Engine worker faulted during bounded-memory transfer.");
            }
            Console.WriteLine($"WIRE_ROUNDTRIP_OK|{received}|{available}|{digest}|{source.LargestReadRequest}");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static async Task CrashWriterAsync(string root, CancellationToken cancellationToken)
    {
        // Keep every owner alive until the parent kills us, with loser pages on disk.
        var engine = BlobDatabaseEngine.Create("blob-wire-crash", new()
        {
            RootPath = root,
            CheckpointInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1)
        });
        var database = await engine.CreateDatabaseAsync("crash", cancellationToken);
        var session = await database.CreateSessionAsync(cancellationToken);
        var container = await session.CreateContainerAsync("objects", cancellationToken);
        await using (var committed = await container.OpenWriteAsync("committed", cancellationToken: cancellationToken))
        {
            await committed.WriteAsync("committed payload"u8.ToArray(), cancellationToken);
        }
        var pending = await container.OpenWriteAsync("incomplete", cancellationToken: cancellationToken);
        await pending.WriteAsync(new byte[64 * 1024], cancellationToken);
        await pending.FlushAsync(cancellationToken);
        foreach (var worker in engine.Workers)
        {
            if (worker.Kind is DatabaseEngineWorkerKind.WriteAheadFlush or DatabaseEngineWorkerKind.PageWriteBack)
            {
                if (!((DatabaseEngineWorker)worker).RunIteration(cancellationToken))
                {
                    throw new InvalidOperationException("Crash preparation worker failed.", worker.Fault);
                }
            }
        }
        Console.WriteLine("CRASH_READY");
        await Console.Out.FlushAsync(cancellationToken);
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        GC.KeepAlive(pending);
        GC.KeepAlive(session);
        GC.KeepAlive(engine);
    }

    private static string ExpectedDigest()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[32 * 1024];
        for (long offset = 0; offset < blobLength;)
        {
            int count = (int)Math.Min(buffer.Length, blobLength - offset);
            for (int index = 0; index < count; index++)
            {
                long position = offset + index;
                buffer[index] = unchecked((byte)(position * 31 + position / 251 + 17));
            }
            hash.AppendData(buffer.AsSpan(0, count));
            offset += count;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private sealed class PatternStream : Stream
    {
        private long _offset;
        internal int LargestReadRequest { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LargestReadRequest = Math.Max(LargestReadRequest, buffer.Length);
            int count = (int)Math.Min(buffer.Length, blobLength - _offset);
            for (int index = 0; index < count; index++)
            {
                long position = _offset + index;
                buffer.Span[index] = unchecked((byte)(position * 31 + position / 251 + 17));
            }
            _offset += count;
            return ValueTask.FromResult(count);
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
