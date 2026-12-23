using System.IO;

using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Storage;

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
}
