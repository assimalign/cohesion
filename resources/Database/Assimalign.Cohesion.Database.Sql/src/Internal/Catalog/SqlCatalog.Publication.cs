using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlCatalog
{
    // Test fault for publications that have no definition callback. Never run
    // test code under the image monitor.
    internal static Exception? PublicationFault { get; set; }

    private TransactionCheckpointInterlock Interlock => TransactionCheckpointInterlock.ForStorage(_storage);

    // Check before even a cached allocation or a reentrant writer acquisition.
    private object Writer(bool allocating = false)
    {
        Interlock.ThrowIfWriteNested();
        if (allocating) { AllocationEntering?.Invoke(); }
        return _writer;
    }

    // A statement checks before taking its first grant. A retry already reported
    // the refused admission, so it passes no bracket class to the wait.
    internal ValueTask WaitForAdmissionAsync(CancellationToken cancellationToken, string? bracketClass = "SqlCatalog")
        => Interlock.WaitForAdmissionAsync(bracketClass, cancellationToken: cancellationToken);

    // Only the outer entry retries. Each attempt revalidates under _writer and
    // reaches at most one physical write. Keep initial argument failures synchronous.
    private ValueTask<T> WriteAsync<T>(Func<T> attempt, CancellationToken cancellationToken)
    {
        try { return new ValueTask<T>(attempt()); }
        catch (TransactionAdmissionCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return RetryAsync(attempt, cancellationToken);
        }

        async ValueTask<T> RetryAsync(Func<T> retry, CancellationToken token)
        {
            while (true)
            {
                System.Diagnostics.Debug.Assert(!Monitor.IsEntered(_writer));
                await WaitForAdmissionAsync(token, bracketClass: null).ConfigureAwait(false);
                try { return retry(); }
                catch (TransactionAdmissionCanceledException) when (!token.IsCancellationRequested) { }
            }
        }
    }

    private ValueTask WriteAsync(Action attempt, CancellationToken cancellationToken)
    {
        var pending = WriteAsync(() => { attempt(); return true; }, cancellationToken);
        return pending.IsCompletedSuccessfully ? default : new ValueTask(pending.AsTask());
    }

    // Expression evaluation is synchronous. Never hold the writer across a
    // checkpoint wait, even on a cache miss during sequence or identity refill.
    private void WaitForAdmission(CancellationToken cancellationToken)
    {
        System.Diagnostics.Debug.Assert(!Monitor.IsEntered(_writer));
        WaitForAdmissionAsync(cancellationToken, bracketClass: null).AsTask().GetAwaiter().GetResult();
    }

    private enum Confirmation
    {
        Wait,
        PendingReservation,
        BackgroundReclamation
    }

    // The caller holds _writer. Stage physical changes under admission and keep
    // the image readable through gate release, any checkpoint and confirmation.
    private void Write(long owner, CancellationToken cancellationToken, Func<StorageTransaction, Action> stage,
        Confirmation confirmation = Confirmation.Wait, SqlCatalogTable[]? keepVersions = null)
    {
        bool appended = false;
        SqlCatalogTable[]? added = null;
        try
        {
            StorageTransaction written;
            Action publish;
            long lsn;
            using (Interlock.EnterIndependent("SqlCatalog", owner, cancellationToken, waitForAdmission: false))
            using (var transaction = _storage.BeginTransaction("SqlCatalog", owner))
            {
                publish = stage(transaction);
                if (keepVersions is not null) { added = PrepareKeptReadVersions(keepVersions); }
                // Commit(false) alone permits a volatile journal. Check support
                // before appending a record that needs durable confirmation.
                if (confirmation != Confirmation.PendingReservation)
                {
                    var policy = _storage.CommitDurability;
                    if (policy != StorageCommitDurability.None && !_storage.Journal.SupportsDurableFlush)
                    {
                        throw new NotSupportedException(string.Format(CultureInfo.CurrentCulture,
                            ErrorMessages.CatalogCommitNotSupported, transaction.Sequence, policy));
                    }
                }
                transaction.Commit(awaitDurability: false);
                appended = true;
                lsn = _storage.WriteAheadJournal.LastLsn;
                written = transaction;
            }
            if (confirmation == Confirmation.Wait) { written.ConfirmCommit(); }
            lock (_sync)
            {
                try
                {
                    if (PublicationFault is { } fault) { throw fault; }
                    publish();
                }
                catch (Exception failure) { throw FenceCommitted(failure); }
                // A background removal neither creates nor confirms a reservation.
                if (confirmation != Confirmation.BackgroundReclamation)
                {
                    _pendingReservationLsn = confirmation == Confirmation.Wait ? 0 : lsn;
                }
            }
        }
        catch (StorageOfflineException offline) when (offline.CommitRecordWritten) { throw; }
        catch (Exception failure) when (appended) { throw FenceCommitted(failure); }
        finally
        {
            if (!appended && added is not null)
            {
                foreach (var table in added) { _keptReadVersions.Remove(table); }
            }
        }
    }

    private StorageOfflineException FenceCommitted(Exception failure)
    {
        try { _storage.TakeOffline(StorageOfflineCause.ProvisioningFailure, ErrorMessages.CatalogPublicationFailed, failure); }
        catch (Exception fence)
        {
            // No caller may continue against a committed, unfenced image.
            Environment.FailFast(nameof(Write), fence);
        }
        return StorageOfflineException.CommitUnconfirmed(_storage.OfflineError!);
    }
}
