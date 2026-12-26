using System;

namespace Assimalign.Cohesion.Database.Storage;

/// <summary>
/// Raised when a storage, or its journal, is offline: a durable flush of its journal or of its
/// data file failed (#1243), a write of the journal's append buffer did (#1252), a write of its
/// file header failed after the header slot write was issued (#1268), or a page of a rolled-back
/// transaction could not be restored, and nothing may be written to either file again until the
/// storage is reopened, whose recovery reads the journal and decides what it holds.
/// </summary>
/// <remarks>
/// <para>
/// A failed fsync leaves the outcome of every record written since the last successful one
/// unknown: the operating system may have kept the bytes, or dropped them and marked the pages
/// clean, so a retry can report success for writes that never reached the device (PostgreSQL's
/// 2018 "fsyncgate"). PostgreSQL therefore stops the server on a WAL fsync failure
/// (<c>issue_xlog_fsync</c> raises <c>PANIC</c>, <c>src/backend/access/transam/xlog.c:9877-9937</c>),
/// treats a failure inside the commit critical section the same way
/// (<c>RecordTransactionCommit</c>, <c>src/backend/access/transam/xact.c:1470-1583</c>), and with
/// <c>data_sync_retry</c> off (its default) panics on a data-file fsync failure too, because a
/// later fsync "might falsely report success" (<c>data_sync_elevel</c>,
/// <c>src/backend/storage/file/fd.c:3966-3987</c>). A storage here goes offline instead of stopping
/// the process: the failing call throws this exception, and so does every later journal append,
/// flush, checkpoint, page write-back and header write of the same instance.
/// </para>
/// <para>
/// A failed header slot write goes offline for a reason of its own: the slot may already be the
/// newest generation on the media, so no header write may run again in this process, and without
/// one no checkpoint can truncate the journal. A storage that kept accepting commits would grow
/// its journal without bound; PostgreSQL stops on a failed control-file write
/// (<c>src/common/controldata_utils.c:245-265</c>).
/// </para>
/// <para>
/// A rolled-back page that cannot be restored leaves a part of the change in memory. No later
/// operation takes it back, and a reader could take it for data, so the storage stops until
/// recovery rebuilt the page.
/// </para>
/// <para>
/// An engine takes a storage offline too, when it gives up on it (owner decision 25 of
/// 2026-10-06): a background worker's work on the storage failed as many times in a row as the
/// engine allows, or the journal grew past the engine's hard cap while its checkpoints kept
/// failing. <see cref="Cause"/> then names the worker or the cap, the message names the worker, and
/// <see cref="Exception.InnerException"/> is the worker's last failure. Neo4j panics a database the
/// same way once its checkpoint fails ten times in a row
/// (<c>community/kernel/src/main/java/org/neo4j/wal/checkpoint/CheckPointScheduler.java:41-75</c>).
/// </para>
/// <para>
/// The message leads with <see cref="ErrorCode"/>; <see cref="Exception.InnerException"/> is the
/// failure that took the storage offline.
/// </para>
/// </remarks>
public sealed class StorageOfflineException : StorageException
{
    /// <summary>
    /// The code that leads the message: the storage is offline (a write or flush of the journal, a
    /// durable flush of the data file, a write of the file header or the restore of a rolled-back
    /// page failed, or its engine gave up on it; see <see cref="Cause"/>).
    /// </summary>
    public const string ErrorCode = "CK06002";

    /// <summary>
    /// Initializes a new <see cref="StorageOfflineException"/>.
    /// </summary>
    /// <param name="message">The message, which leads with <see cref="ErrorCode"/>.</param>
    /// <param name="offlineCause">What failed, for <see cref="Cause"/>.</param>
    /// <param name="cause">The failure that took the storage offline.</param>
    internal StorageOfflineException(string message, StorageOfflineCause offlineCause, Exception cause)
        : base(message, cause)
    {
        Cause = offlineCause;
    }

    /// <summary>
    /// Gets what failed and took the storage offline: getting the journal onto its file (a drain
    /// of its append buffer or a flush, durable or not), a durable flush of the data file, a write
    /// of the file header, the restore of a rolled-back page, or, when its engine gave up on it, the
    /// background worker whose work kept failing or the journal cap. An engine's offline refusal names it; a caller that tells the
    /// causes apart reads this, never the message.
    /// </summary>
    public StorageOfflineCause Cause { get; }

    /// <summary>
    /// Gets whether this operation failed after its commit record was appended.
    /// </summary>
    /// <remarks>
    /// Any failure after the append sets this flag, including a failure to finish
    /// the bracket, confirm it with <see cref="StorageTransaction.ConfirmCommit"/>
    /// or publish its changes. The bracket ends committed in memory. Recovery
    /// determines whether the commit survived. An engine reports this outcome as
    /// unconfirmed so the caller knows to check for effects before retrying.
    /// A refusal of another operation, including <see cref="Storage.EnsureCommitDurable"/>,
    /// leaves the flag clear.
    /// </remarks>
    public bool CommitRecordWritten { get; private init; }

    /// <summary>
    /// Finds the <see cref="StorageOfflineException"/> in a failure: the failure itself, an
    /// exception in its chain of inner exceptions, or one an <see cref="AggregateException"/>
    /// on that chain carries.
    /// </summary>
    /// <param name="error">The failure to search, or null.</param>
    /// <returns>The first offline exception found, or null when there is none.</returns>
    public static StorageOfflineException? Find(Exception? error)
    {
        // A bounded walk: a pathological inner-exception cycle cannot loop forever.
        for (int depth = 0; error is not null && depth < 64; depth++)
        {
            if (error is StorageOfflineException offline)
            {
                return offline;
            }

            if (error is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (Find(inner) is { } found)
                    {
                        return found;
                    }
                }

                return null;
            }

            error = error.InnerException;
        }

        return null;
    }

    /// <summary>
    /// Creates the exception the first failure of a durable flush throws.
    /// </summary>
    /// <param name="offlineCause">What failed: <see cref="StorageOfflineCause.JournalFlush"/> or <see cref="StorageOfflineCause.DataFlush"/>.</param>
    /// <param name="cause">The failure.</param>
    internal static StorageOfflineException Create(StorageOfflineCause offlineCause, Exception cause)
        => Create(offlineCause, Describe(offlineCause), cause);

    /// <summary>
    /// Creates the exception the first failure of a write or flush throws, naming the exact
    /// operation: the journal reports every failure of its medium as
    /// <see cref="StorageOfflineCause.JournalFlush"/> and tells a drain of its append buffer
    /// ("a write of the journal", #1252) from an fsync ("a durable flush of the journal") here.
    /// </summary>
    /// <param name="offlineCause">What failed, for <see cref="Cause"/>.</param>
    /// <param name="what">The operation that failed, for the message.</param>
    /// <param name="cause">The failure.</param>
    internal static StorageOfflineException Create(StorageOfflineCause offlineCause, string what, Exception cause)
        => new(
            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.OfflineExceptionCreateStorageOffline, ErrorCode, what, cause.Message),
            offlineCause,
            cause);

    /// <summary>
    /// Describes what failed, for a message: the phrase each cause reads as in the storage's text.
    /// The journal names its exact operation instead (<see cref="Create(StorageOfflineCause, string, Exception)"/>),
    /// so <see cref="StorageOfflineCause.JournalFlush"/> reads as the whole family here.
    /// </summary>
    /// <param name="offlineCause">The cause.</param>
    /// <returns>The phrase, such as <c>a durable flush of the data file</c>.</returns>
    internal static string Describe(StorageOfflineCause offlineCause) => offlineCause switch
    {
        StorageOfflineCause.JournalFlush => ErrorMessages.ExceptionDescribeStorageOffline,
        StorageOfflineCause.DataFlush => ErrorMessages.ExceptionDescribeStorageOffline2,
        StorageOfflineCause.HeaderWrite => ErrorMessages.ExceptionDescribeStorageOffline3,
        StorageOfflineCause.PageRestore => ErrorMessages.DescribePageRestore,
        _ => ErrorMessages.ExceptionDescribeStorageOffline4,
    };

    /// <summary>
    /// Gets whether <paramref name="offlineCause"/> is one an engine takes a storage offline with
    /// when it gives up on it (owner decision 25), as opposed to a failure of the storage's own
    /// device operations.
    /// </summary>
    /// <param name="offlineCause">The cause.</param>
    /// <returns>True for the worker failure causes and the journal size limit.</returns>
    internal static bool IsEngineCause(StorageOfflineCause offlineCause)
        => offlineCause is >= StorageOfflineCause.CheckpointFailures and <= StorageOfflineCause.RecoveryInterrupted;

    /// <summary>
    /// Creates the exception that takes a storage offline because its engine gave up on it (owner
    /// decision 25 of 2026-10-06): a background worker's work on it kept failing, or its journal
    /// grew past the engine's hard cap while its checkpoints kept failing.
    /// </summary>
    /// <param name="offlineCause">The engine's cause, for <see cref="Cause"/>.</param>
    /// <param name="reason">What the engine gave up on, naming the worker, for the message.</param>
    /// <param name="failure">The worker's last failure.</param>
    internal static StorageOfflineException EngineGaveUp(StorageOfflineCause offlineCause, string reason, Exception failure)
        => new(
            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExceptionEngineGaveUpStorageOffline, ErrorCode, reason, failure.Message),
            offlineCause,
            failure);

    /// <summary>
    /// Creates the exception a failed file header write throws once its header slot write was
    /// issued: the slot may already be the newest generation on the media, so the storage stops
    /// writing altogether rather than keep accepting work no checkpoint could truncate (#1268).
    /// </summary>
    /// <param name="cause">The failure of the slot write or of the flush after it.</param>
    internal static StorageOfflineException HeaderWriteFailed(Exception cause)
        => new(
            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.HeaderWriteFailedStorageOffline, ErrorCode, Describe(StorageOfflineCause.HeaderWrite), cause.Message),
            StorageOfflineCause.HeaderWrite,
            cause);

    /// <summary>
    /// Creates the exception a rollback throws once restoring a page kept failing: the pages in
    /// memory still hold a part of the change, so the storage stops until recovery rebuilt them.
    /// </summary>
    /// <param name="cause">The last failure of the restore.</param>
    internal static StorageOfflineException PageRestoreFailed(Exception cause)
        => new(
            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.PageRestoreFailed, ErrorCode, Describe(StorageOfflineCause.PageRestore), cause.Message),
            StorageOfflineCause.PageRestore,
            cause);

    /// <summary>
    /// Creates the refusal of a later operation, carrying the failure that took the storage offline.
    /// </summary>
    /// <param name="offline">The exception the first failure threw.</param>
    internal static StorageOfflineException Refusal(StorageOfflineException offline)
        => new(offline.Message, offline.Cause, offline.InnerException!);

    /// <summary>
    /// Creates the exception for any failure after a commit record was appended.
    /// </summary>
    /// <param name="offline">The failure that took the storage offline.</param>
    /// <returns>
    /// A new exception with <see cref="CommitRecordWritten"/> set and the same
    /// message, cause and inner exception as <paramref name="offline"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="offline"/> is null.</exception>
    public static StorageOfflineException CommitUnconfirmed(StorageOfflineException offline)
    {
        ArgumentNullException.ThrowIfNull(offline);
        return new StorageOfflineException(offline.Message, offline.Cause, offline.InnerException!) { CommitRecordWritten = true };
    }
}
