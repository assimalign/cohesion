using System;
using System.Globalization;
using System.IO;

using Assimalign.Cohesion.Database.Storage.Units;

// Deviates from RootNamespace because each engine compiles the same file checks.
namespace Assimalign.Cohesion.Database;

internal static class DatabaseCreation
{
    // An ordinary open of a complete database keeps the model's existing sharing policy.
    // Provisioning a declaration also checks for a live creator before opening either set.
    internal static void CheckFiles(string name, string directory, string set, bool create, bool declared,
        Func<string, bool, DatabaseException> refuse, bool hasCatalog = false, string? claim = null, bool reportMissingPrimary = false)
    {
        try
        {
            // Directory.Exists also returns false for denied access. Treat only a
            // genuinely missing directory as free to create.
            FileAttributes attributes;
            try { attributes = File.GetAttributes(directory); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return; }
            if ((attributes & FileAttributes.Directory) == 0)
            {
                throw DatabaseFileLease.UnsafeDirectory(name);
            }

            var primary = DatabaseFileNames.GetFiles(string.Empty, set);
            var catalog = hasCatalog ? DatabaseFileNames.GetFiles(string.Empty, DatabaseFileNames.CatalogFileSet) : default;
            // Only a declaration, or an engine that finds a creation claim, removes files or
            // continues a creation. Every other caller can only be refused.
            bool acts = declared || claim is not null && File.Exists(Path.Combine(directory, claim));
            if (Complete(directory, set) && (!hasCatalog || Complete(directory, DatabaseFileNames.CatalogFileSet)))
            {
                if (acts)
                {
                    DatabaseFileLease.CheckBusy(name, directory, key =>
                        key == claim || BelongsTo(key, primary) || hasCatalog && BelongsTo(key, catalog));
                }
                return;
            }

            bool removed = false;
            Action<DatabaseFileLease> inspect = lease =>
            {
                long? dataLength = lease.Length(primary.Data);
                bool hasData = dataLength.HasValue;
                if (dataLength > Page.Size)
                {
                    // SQL diagnoses missing sidecars together with its catalog probes.
                    if (claim is null && (lease.Length(primary.Journal) is null || lease.Length(primary.Backup) is null))
                    {
                        throw refuse(name, true);
                    }
                    return;
                }

                bool safe = CanRestart(lease, primary, hasCatalog, claim);
                if (safe && declared && create)
                {
                    // Every subset still meets the same test after a crash. Retain the primary
                    // name until the end to keep competing creators from claiming it mid-cleanup.
                    var files = lease.RequireExclusive();
                    foreach (var (key, file) in files)
                    {
                        if (key != primary.Data) { File.Delete(file.Name); }
                    }
                    if (files.TryGetValue(primary.Data, out var data)) { File.Delete(data.Name); }
                    removed = true;
                    return;
                }

                var failure = refuse(name, !safe);
                if (!hasData && (hasCatalog || reportMissingPrimary))
                {
                    failure = DatabaseException.CreateEngineFailure("CK06004", DatabaseFileNames.GetLeftoverRefusal(name, directory));
                }
                if (!hasData && !safe)
                {
                    string message = string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.DatabaseFilesWithoutData, name);
                    failure = DatabaseException.CreateEngineFailure(failure.Diagnostics[0].Code!, message);
                }
                if (!create && (!hasData || safe && declared))
                {
                    // The builder retries absence through create, which takes fresh locks and rechecks.
                    throw new DatabaseNotFoundException(failure.Message, failure.Diagnostics, failure);
                }
                throw failure;
            };

            // A refused open of a database whose data is past its first page opens none of
            // its files: it classifies the same listing without a handle (#1238).
            var data = new FileInfo(Path.Combine(directory, primary.Data));
            if (!acts && data.Exists && data.Length > Page.Size) { DatabaseFileLease.WithListing(name, directory, inspect); }
            else { DatabaseFileLease.WithFiles(name, directory, inspect); }
            if (removed) { DatabaseFileLease.RemoveDirectory(name, directory); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw DatabaseFileLease.UnsafeDirectory(name, error);
        }
    }

    private static bool Complete(string directory, string set)
    {
        var paths = DatabaseFileNames.GetFiles(directory, set);
        var data = new FileInfo(paths.Data);
        return data.Exists && !DatabaseFileLease.IsLink(data) && data.Length > Page.Size
            && File.Exists(paths.Journal) && File.Exists(paths.Backup);
    }

    private static bool BelongsTo(string key, DatabaseFileNames.FileSetPaths set)
        => key == set.Data || key == set.Journal || key == set.Backup;

    // A first create flushes two pages before use. A nonempty log or backup can contain
    // the only surviving commit, even when its own data file has disappeared.
    private static bool CanRestart(DatabaseFileLease lease, DatabaseFileNames.FileSetPaths primary,
        bool hasCatalog, string? claim)
    {
        var catalog = hasCatalog ? DatabaseFileNames.GetFiles(string.Empty, DatabaseFileNames.CatalogFileSet) : default;
        foreach (string key in lease.Names)
        {
            if (key == claim) { continue; }
            if (key == primary.Data || hasCatalog && key == catalog.Data)
            {
                if (lease.Length(key) > Page.Size) { return false; }
            }
            else if (key == primary.Journal || key == primary.Backup || hasCatalog && (key == catalog.Journal || key == catalog.Backup))
            {
                if (lease.Length(key) != 0) { return false; }
            }
            else { return false; }
        }
        return true;
    }
}
