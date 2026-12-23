using System.IO;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests.TestObjects;

internal static class KeyValueStorageExtensions
{
    // A StorageStream keeps its handle and durability capabilities. Wrap an ordinary stream once.
    extension(KeyValueStorage)
    {
        internal static KeyValueStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name)
            => KeyValueStorage.Create(data, journal, backup, name, durability: null);

        internal static KeyValueStorage Create(Stream data, Stream journal, Stream backup, string name)
            => KeyValueStorage.Create(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), name, durability: null);

        internal static KeyValueStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen = true)
            => KeyValueStorage.Open(data, journal, backup, checkpointOnOpen, durability: null);

        internal static KeyValueStorage Open(Stream data, Stream journal, Stream backup, bool checkpointOnOpen = true)
            => KeyValueStorage.Open(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), checkpointOnOpen, durability: null);
    }
}
