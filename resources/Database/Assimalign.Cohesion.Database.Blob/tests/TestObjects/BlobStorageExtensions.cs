using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Tests.TestObjects;

internal static class BlobStorageExtensions
{
    // A StorageStream keeps its handle and durability capabilities. Wrap an ordinary stream once.
    extension(BlobStorage)
    {
        internal static BlobStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name)
            => BlobStorage.Create(data, journal, backup, name, durability: null);

        internal static BlobStorage Create(Stream data, Stream journal, Stream backup, string name)
            => BlobStorage.Create(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), name, durability: null);

        internal static BlobStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen = true)
            => BlobStorage.Open(data, journal, backup, checkpointOnOpen, durability: null);

        internal static BlobStorage Open(Stream data, Stream journal, Stream backup, bool checkpointOnOpen = true)
            => BlobStorage.Open(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), checkpointOnOpen, durability: null);
    }

    // Content without a catalog. The step that belongs into the bracket of the catalog change gets a bracket of its own.
    extension(BlobStorage storage)
    {
        internal Stream OpenUpload(TransactionCoordinator coordinator, TransactionContext context,
            Func<BlobContentReference, ValueTask> complete, Func<Exception, ValueTask> abort, CancellationToken cancellationToken = default)
            => storage.OpenWrite(coordinator, context, async (content, writeRest) =>
            {
                if (writeRest is not null)
                {
                    content = content with { Head = await coordinator.ApplyStatementAsync(context, writeRest, cancellationToken) };
                }
                await complete(content);
            }, abort, cancellationToken);

        internal async ValueTask TombstoneAsync(TransactionCoordinator coordinator, TransactionContext context, BlobContentReference content)
        {
            if (await storage.TombstoneContentAsync(coordinator, context, content) is { } removeRest)
            {
                await coordinator.ApplyStatementAsync(context, bracket => { removeRest(bracket); return true; });
            }
        }
    }
}
