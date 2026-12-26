using System;
using System.IO;

using Assimalign.Cohesion.Database.Storage;

// Deviates from RootNamespace because each model compiles its own file handling.
namespace Assimalign.Cohesion.Database;

internal static class DatabaseFiles
{
    // FileShare.Read excludes writers on Windows. On Unix it requests a shared
    // lock that another writer can take. Only FileShare.None requests an exclusive lock.
    internal static readonly FileShare WriterShare = OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None;

    internal static void Open(string name, string directory, string set, bool create,
        out StorageStream data, out StorageStream journal, out StorageStream backup)
    {
        var paths = DatabaseFileNames.GetFiles(directory, set);
        StorageStream? primary = null, log = null;
        try
        {
            primary = OpenFile(paths.Data, create);
            log = OpenFile(paths.Journal, create);
            backup = OpenFile(paths.Backup, create);
        }
        catch (Exception error)
        {
            // Release the partial set on every failure before handing control back.
            log?.Dispose();
            primary?.Dispose();
            if (error is IOException conflict && DatabaseFileLease.IsSharingConflict(conflict))
            {
                throw DatabaseFileLease.Busy(name, conflict);
            }
            throw;
        }
        data = primary;
        journal = log;
    }

    private static StorageStream OpenFile(string path, bool create)
        => StorageStream.FromFile(path, create ? FileMode.CreateNew : FileMode.Open, WriterShare);

    internal static void CloseAfterFailure(Storage.Storage storage, string reason, Exception failure)
    {
        // A failed fence must leave the storage open. Closing it online could checkpoint partial recovery.
        if (!storage.IsOffline) { storage.TakeOffline(StorageOfflineCause.RecoveryInterrupted, reason, failure); }
        storage.Dispose();
    }
}
