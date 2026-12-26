using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

// Deviates from the namespace-matches-assembly rule: stateless shared source retains its owning namespace.
namespace Assimalign.Cohesion.Database.Internal;

// Stateless exception inspection linked into the model engines. Successful statements never
// call this walker; unwrapped failures avoid its traversal allocations too.
internal static class DatabaseFailure
{
    internal static T? Find<T>(Exception? error) where T : Exception
    {
        if (error is T found) { return found; }
        if (error is null || (error.InnerException is null && error is not AggregateException)) { return null; }
        return Walk(error).OfType<T>().FirstOrDefault();
    }

    internal static IEnumerable<Exception> Walk(Exception error)
    {
        var pending = new Stack<Exception>();
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Push(error);
        while (pending.TryPop(out var next))
        {
            if (!visited.Add(next)) { continue; }
            yield return next;
            if (next is AggregateException aggregate)
            {
                for (int index = aggregate.InnerExceptions.Count - 1; index >= 0; index--)
                { pending.Push(aggregate.InnerExceptions[index]); }
            }
            else if (next.InnerException is { } inner) { pending.Push(inner); }
        }
    }

    internal static DatabaseException? TranslateUndoFailure(Exception error)
        => error is DatabaseException { Diagnostics: [{ Code: "CK04009" }, ..] } pending ? pending
            : Transactions.TransactionCoordinator.GetUndoFailureCode(error) is { } code
            ? new DatabaseException(error.Message, [new Types.Diagnostic
            { Code = code, Message = error.Message, Severity = Types.DiagnosticSeverity.Error }], error)
            : null;

    // Named controls first use the model's ordinary statement translator. Only then may a
    // still-active undo fence replace its code, retaining that translated cause. Cancellation
    // before admission and lifecycle/corruption failures keep their existing contracts.
    internal static Exception TranslateSavepointFailure(Exception reported, Transactions.TransactionContext? context)
    {
        return context is not null && Transactions.TransactionCoordinator.IsPartialUndoPending(context)
            && reported is not OperationCanceledException
            && Find<DatabaseOfflineException>(reported) is null
            && Find<DatabaseTransactionCommitUnconfirmedException>(reported) is null
            && Find<StorageOfflineException>(reported) is null
            && reported is not DatabaseException { Diagnostics: [{ Code: "CK07004" }, ..] }
            && Find<ObjectDisposedException>(reported) is null
            && !IsCorruption(reported)
            ? reported is DatabaseException { Diagnostics: [{ Code: "CK04009" }, ..] } ? reported
                : new DatabaseException(reported.Message, [new Types.Diagnostic
                { Code = "CK04009", Message = reported.Message, Severity = Types.DiagnosticSeverity.Error }], reported)
            : reported;
    }

    // A statement whose transaction or database another thread ended reports that end. Its own failure only says
    // what the content the end took back made of it, damage included. The failures below stay true all the same:
    // the caller, a deadlock or a limit of the transaction stopped the statement, it already reports the end, or the
    // outcome is on disk. A refused undo is none of them, because the end has closed the savepoints.
    internal static bool StaysTrueAfterEnd(Exception error)
        => error is OperationCanceledException or OutOfMemoryException
            or DatabaseException { Diagnostics: [{ Code: "CK04002" or "CK04005" or "CK04006" or "CK07004" or "CS04005" or "CV04101" }, ..] }
            or Transactions.TransactionLockTimeoutException or Transactions.TransactionAbortedException
            or Transactions.TransactionCommitUnconfirmedException or DatabaseTransactionAbortedException
            or DatabaseTransactionCommitUnconfirmedException or DatabaseOfflineException
            || Find<StorageOfflineException>(error) is not null || Find<Transactions.TransactionUndoLimitException>(error) is not null;

    // The error that reports the end carries the statement's own failure, so that a defect it shows is not lost. A
    // storage or damage failure stays out: the callers search the inner failures for one and would report that instead.
    // Real damage is found again by the next statement that reads it. An end that names its own cause keeps that.
    internal static Exception ReportEnd(Exception end, Exception error)
        => end is DatabaseException { InnerException: null } refusal && refusal.GetType() == typeof(DatabaseException) && !IsStorageFailure(error)
            ? new DatabaseException(refusal.Message, refusal.Diagnostics, error) : end;

    internal static bool IsCorruption(Exception error)
        => Find<DatabaseCorruptionException>(error) is not null
            || StorageCorruptionException.Find(error) is not null || Find<IndexCorruptionException>(error) is not null;

    internal static bool IsStorageOperationFailure(Exception error)
        => Find<StorageException>(error) is not null || Find<IOException>(error) is not null
            || Find<UnauthorizedAccessException>(error) is not null;

    // Called from the catch body after the registry lock and any failed storage have
    // been released. Null tells the caller to rethrow with the original stack.
    internal static DatabaseException? TranslateOpenFailure<TCatalog>(DatabaseName name, bool create,
        Exception error, string storageCode, string offlineCode, string? catalogCode = null,
        Func<string, bool, DatabaseException>? refuseInterruptedCreation = null) where TCatalog : Exception
    {
        if (error is OperationCanceledException or ObjectDisposedException or OutOfMemoryException) { return null; }

        // The base translates storage corruption. Supply the model's recovery advice
        // alongside any diagnostics already attached to the damaged record.
        if (StorageCorruptionException.Find(error) is not null)
        {
            if (refuseInterruptedCreation is null) { return null; }
            var advice = refuseInterruptedCreation(name, true).Diagnostics;
            var existing = error is AggregateException aggregate
                ? aggregate.Flatten().InnerExceptions.OfType<DatabaseException>().SelectMany(failure => failure.Diagnostics)
                : (error as DatabaseException)?.Diagnostics ?? [];
            if (catalogCode is not null && error is not DatabaseException && Find<TCatalog>(error) is not null
                && !existing.Any(item => item.Code == catalogCode))
            {
                existing = existing.Append(new Diagnostic
                { Code = catalogCode, Message = error.Message, Severity = DiagnosticSeverity.Error });
            }
            return new DatabaseException(error.Message,
                [.. advice, .. existing.Where(item => item.Code != advice[0].Code)], error);
        }
        if (Find<IndexCorruptionException>(error) is { } corruption)
        {
            return DatabaseCorruptionException.Create(name, corruption, [new Diagnostic
            { Code = catalogCode ?? storageCode, Message = error.Message, Severity = DiagnosticSeverity.Error }]);
        }

        // A commit during initialization belongs to the engine. On open, recovery
        // decides its outcome. A failed create has no database to reopen.
        if (Find<StorageOfflineException>(error) is { } offline)
        {
            // Keep the entire cause chain, but give a create the device detail
            // without the advice to reopen a published database.
            return create ? StorageFailure(name, true, storageCode, error, offline.InnerException?.Message)
                : DatabaseOfflineException.Create(offlineCode, name, offline);
        }

        // A registration read may have been wrapped by the catalog's format check.
        // Keep other coded refusals, including lease failures with an I/O cause.
        if (error is DatabaseException coded && coded.Diagnostics[0].Code != storageCode
            && Find<TCatalog>(error) is null) { return null; }
        if (Find<StorageFormatException>(error) is { } format)
        {
            if (error is DatabaseException) { return null; }
            return DatabaseException.CreateEngineFailure(StorageFormatException.ErrorCode,
                string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.StorageFormatRefused, name, format.Message), error);
        }
        if (Find<IndexFormatException>(error) is { } indexFormat)
        {
            if (error is DatabaseException) { return null; }
            return DatabaseException.CreateEngineFailure(IndexFormatException.ErrorCode, indexFormat.Message, error);
        }
        if (IsStorageOperationFailure(error) || Find<IndexException>(error) is not null)
        {
            return StorageFailure(name, create, storageCode, error);
        }
        return catalogCode is not null && error is not DatabaseException && Find<TCatalog>(error) is not null
            ? DatabaseException.CreateEngineFailure(catalogCode, error.Message, error) : null;
    }

    private static DatabaseException StorageFailure(DatabaseName name, bool create, string code, Exception error, string? detail = null)
        => DatabaseException.CreateEngineFailure(code, string.Format(CultureInfo.CurrentCulture,
            create ? EngineErrorMessages.DatabaseCreationFailed : EngineErrorMessages.DatabaseOpenFailed, name, detail ?? error.Message), error);

    internal static bool IsStorageFailure(Exception error)
        => IsCorruption(error) || (error is not DatabaseException { Diagnostics: [{ Code: "CK04009" }, ..] }
            && Transactions.TransactionCoordinator.GetUndoFailureCode(error) != "CK04009"
            && Find<StorageOfflineException>(error) is null
            && (IsStorageOperationFailure(error)
                || error is DatabaseCorruptionException
                || (Find<IndexException>(error) is not null
                    && (error is not (DatabaseTransactionAbortedException or DatabaseTransactionDeadlockException
                            or Transactions.TransactionAbortedException or Transactions.TransactionDeadlockException)
                        || Find<IndexCorruptionException>(error) is not null))));
}
