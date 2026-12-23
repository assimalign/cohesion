using System;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Catalog;

public sealed partial class SqlCatalog
{
    // Check before even a cached allocation or a reentrant writer acquisition.
    private object Writer(bool allocating = false)
    {
        _storage.Interlock.ThrowIfWriteNested();
        if (allocating) { AllocationEntering?.Invoke(); }
        return _writer;
    }

    // The caller holds _writer. Stage physical changes under admission and keep
    // the image readable through gate release, any checkpoint and confirmation.
    private void Write(long owner, CancellationToken cancellationToken, Func<StorageTransaction, Action> stage,
        bool awaitDurability = true, SqlCatalogTable[]? keepVersions = null)
    {
        bool appended = false;
        SqlCatalogTable[]? added = null;
        try
        {
            StorageTransaction written;
            Action publish;
            long lsn;
            using (_storage.Interlock.EnterIndependent("SqlCatalog", owner, cancellationToken, waitForAdmission: false))
            using (var transaction = _storage.BeginTransaction("SqlCatalog", owner))
            {
                publish = stage(transaction);
                if (keepVersions is not null) { added = PrepareKeptReadVersions(keepVersions); }
                if (awaitDurability) { _storage.EnsureConfirmable(transaction); }
                transaction.Commit(awaitDurability: false);
                appended = true;
                lsn = _storage.LastLsn;
                written = transaction;
            }
            if (awaitDurability) { written.ConfirmCommit(); }
            lock (_sync)
            {
                try { publish(); }
                catch (Exception failure)
                {
                    // Refuse reads of a partial image before releasing the monitor.
                    // Taking storage offline can acquire the journal lock, so do it outside.
                    _publicationFailure = failure;
                    throw;
                }
                _pendingReservationLsn = awaitDurability ? 0 : lsn;
            }
        }
        catch (StorageOfflineException offline) when (appended && offline.CommitRecordWritten) { throw; }
        catch (Exception failure) when (appended)
        {
            // Every failure after append can leave the image behind recovery.
            // Even an offline refusal at gate exit must report the uncertain outcome.
            try { _storage.TakeOffline(StorageOfflineCause.ProvisioningFailure, ErrorMessages.CatalogPublicationFailed, failure); }
            catch (Exception fence)
            {
                // No caller may continue against a committed, unfenced image.
                Environment.FailFast(nameof(Write), fence);
            }
            throw new TransactionCommitUnconfirmedException(ErrorMessages.CatalogPublicationFailed, _storage.OfflineError ?? failure);
        }
        finally
        {
            if (!appended && added is not null)
            {
                foreach (var table in added) { _keptReadVersions.Remove(table); }
            }
        }
    }
}
