using System;
using System.IO;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>
/// Routes SQL engine requests to the storage a test double must create, open or inspect.
/// </summary>
internal abstract class SqlTestStorageStrategy : SqlStorageStrategy
{
    private protected SqlTestStorageStrategy() { }

    /// <inheritdoc />
    public sealed override SqlStorage CreateStorage(string databaseName, bool catalog)
        => CreateStorageCore(new Target(databaseName, catalog));

    /// <inheritdoc />
    public sealed override SqlStorage OpenStorage(string databaseName, bool catalog, CancellationToken cancellationToken = default, bool readOnly = false)
        => OpenStorageCore(new Target(databaseName, catalog), cancellationToken, readOnly);

    /// <inheritdoc />
    public sealed override bool StorageExists(string databaseName, bool catalog)
        => StorageExistsCore(new Target(databaseName, catalog));

    internal sealed override bool RequiresRecovery(string databaseName, bool catalog, CancellationToken cancellationToken = default)
        => RequiresRecoveryCore(new Target(databaseName, catalog), cancellationToken);

    internal sealed override SqlStorageProbe? ProbeStorage(string databaseName, bool catalog)
        => ProbeStorageCore(new Target(databaseName, catalog));

    internal sealed override SqlStorage RestartStorage(string databaseName, bool catalog)
        => RestartStorageCore(new Target(databaseName, catalog));

    protected abstract SqlStorage CreateStorageCore(Target target);
    protected abstract SqlStorage OpenStorageCore(Target target, CancellationToken cancellationToken, bool readOnly);
    protected abstract bool StorageExistsCore(Target target);

    // Only doubles that model the corresponding phase of open supply a pre-scan, probe or restart.
    protected virtual bool RequiresRecoveryCore(Target target, CancellationToken cancellationToken)
        => base.RequiresRecovery(target.Name, target.IsCatalog, cancellationToken);
    protected virtual SqlStorageProbe? ProbeStorageCore(Target target)
        => base.ProbeStorage(target.Name, target.IsCatalog);
    protected virtual SqlStorage RestartStorageCore(Target target)
        => base.RestartStorage(target.Name, target.IsCatalog);

    /// <summary>
    /// Removes the completed creation's claim from the database directory.
    /// </summary>
    protected static void ClearCreationClaim(string directory)
        => File.Delete(Path.Combine(directory, CreationFileName));

    /// <summary>
    /// Maps a database and storage role to the same key in the live and captured dictionaries.
    /// </summary>
    protected static string Key(string databaseName, bool catalog)
        => DatabaseFileNames.GetStorageName(databaseName) + "/" + GetFileSet(catalog);

    /// <summary>
    /// A request for one storage. Resolve its label, file name or dictionary key only on demand.
    /// </summary>
    protected readonly struct Target
    {
        internal Target(string databaseName, bool catalog)
        {
            Name = databaseName;
            IsCatalog = catalog;
        }

        internal string Name { get; }
        internal bool IsCatalog { get; }
        internal string Label => GetLabel(Name, IsCatalog);
        internal string FileSet => GetFileSet(IsCatalog);
        internal string StorageKey => Key(Name, IsCatalog);

        internal SqlStorage Create(SqlStorageStrategy strategy) => strategy.CreateStorage(Name, IsCatalog);
        internal SqlStorage Open(SqlStorageStrategy strategy, CancellationToken cancellationToken = default, bool readOnly = false)
            => strategy.OpenStorage(Name, IsCatalog, cancellationToken, readOnly);
        internal bool Exists(SqlStorageStrategy strategy) => strategy.StorageExists(Name, IsCatalog);
        internal bool RequiresRecovery(SqlStorageStrategy strategy, CancellationToken cancellationToken)
            => strategy.RequiresRecovery(Name, IsCatalog, cancellationToken);

        internal SqlStorage CreatePaused(Func<bool, (StorageStream Data, StorageStream Journal, StorageStream Backup)> openFiles)
        {
            var files = openFiles(IsCatalog);
            return SqlStorage.Create(files.Data, files.Journal, files.Backup, Label, StorageCommitDurability.None);
        }

        internal void PrepareProbe(SqlStorage storage)
        {
            if (IsCatalog)
            {
                SqlTestCatalog.Open(storage).SetRecordSpaceFormatVersionAsync(SqlRowCodec.RecordSpaceFormatVersion).GetAwaiter().GetResult();
            }
        }
    }
}
