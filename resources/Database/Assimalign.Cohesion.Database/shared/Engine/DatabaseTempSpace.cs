using System;
using System.IO;

using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace: stateless shared source retains its owning namespace.
namespace Assimalign.Cohesion.Database.Internal;

// The temporary space of an engine without a temp directory option. Engines of several models can
// share a root, and one directory belongs to one space, so each model has its own folder.
internal static class DatabaseTempSpace
{
    private const long mebibyte = 1024 * 1024;

    // Null keeps temporary data in memory, as an engine without a root keeps its databases.
    internal static StorageTempSpace? Create(string? rootPath, string model, long bufferPoolCapacity, long journalSizeLimit, Func<int> countDatabases)
        => rootPath is null ? null : StorageTempSpace.Create(Path.Combine(rootPath, ".cohesion-temp", model), null,
            () => GetFreeSpaceFloor(bufferPoolCapacity, journalSizeLimit, countDatabases()));

    // Temporary files leave room for each open database's journal and buffer pool, and a quarter
    // more. An engine that opens its first database counts as one. A journal without a limit leaves no
    // room for temporary files.
    internal static long GetFreeSpaceFloor(long bufferPoolCapacity, long journalSizeLimit, int databases)
    {
        try
        {
            checked
            {
                long bytes = mebibyte + Math.Max(1, databases) * (bufferPoolCapacity + journalSizeLimit);
                return bytes + Math.Max(mebibyte, bytes / 4 + 1);
            }
        }
        catch (OverflowException) { return long.MaxValue; }
    }
}
