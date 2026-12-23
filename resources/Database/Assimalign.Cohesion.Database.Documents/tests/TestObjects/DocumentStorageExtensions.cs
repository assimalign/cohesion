using System.IO;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

internal static class DocumentStorageExtensions
{
    // A StorageStream keeps its handle and durability capabilities. Wrap an ordinary stream once.
    extension(DocumentStorage)
    {
        internal static DocumentStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name)
            => DocumentStorage.Create(data, journal, backup, name, durability: null);

        internal static DocumentStorage Create(Stream data, Stream journal, Stream backup, string name)
            => DocumentStorage.Create(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), name, durability: null);

        internal static DocumentStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen = true)
            => DocumentStorage.Open(data, journal, backup, checkpointOnOpen, durability: null);

        internal static DocumentStorage Open(Stream data, Stream journal, Stream backup, bool checkpointOnOpen = true)
            => DocumentStorage.Open(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), checkpointOnOpen, durability: null);
    }
}
