using System.IO;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

internal static class SqlStorageExtensions
{
    // A StorageStream keeps its handle and durability capabilities. Wrap an ordinary stream once.
    extension(SqlStorage)
    {
        internal static SqlStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name)
            => SqlStorage.Create(data, journal, backup, name, durability: null);

        internal static SqlStorage Create(Stream data, Stream journal, Stream backup, string name)
            => SqlStorage.Create(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), name, durability: null);

        internal static SqlStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen = true)
            => SqlStorage.Open(data, journal, backup, checkpointOnOpen, durability: null);

        internal static SqlStorage Open(Stream data, Stream journal, Stream backup, bool checkpointOnOpen = true)
            => SqlStorage.Open(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), checkpointOnOpen, durability: null);
    }
}
