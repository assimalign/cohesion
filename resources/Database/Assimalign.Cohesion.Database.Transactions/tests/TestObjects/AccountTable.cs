using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

/// <summary>
/// Accounts kept as versioned records over a real storage and coordinator, the way an engine keeps
/// rows. A transfer replaces the versions of two accounts, so every correct snapshot sees exactly one
/// version of each account and the same total. A version purged while a snapshot still sees it, or a
/// writer read as committed half way, breaks one of the two.
/// </summary>
internal sealed class AccountTable : IDisposable
{
    internal const int Accounts = 12;
    internal const long OpeningBalance = 1_000;
    internal const long Total = Accounts * OpeningBalance;

    private const ulong tableId = 7;
    private const int recordSize = RecordVersionStamp.HeaderSize + 12;

    private readonly UndoTestStorage _storage = new(poolCapacity: 2_048);

    // Each account's version locations, as an index would list them; each list is its own lock.
    private readonly List<ulong>[] _versions = new List<ulong>[Accounts];

    internal AccountTable()
    {
        Coordinator = new TransactionCoordinator(_storage, _storage.Log, _storage.Records);

        using var seed = _storage.BeginTransaction();
        for (int account = 0; account < Accounts; account++)
        {
            var (page, slot) = _storage.Insert(seed, Encode(TransactionSequence.None, account, OpeningBalance));
            _versions[account] = [UndoTestStorage.Pack(page, slot)];
        }
        seed.Commit();
    }

    internal TransactionCoordinator Coordinator { get; }

    internal static LockResource Resource(int account) => LockResource.Entry(tableId, (ulong)account);

    /// <summary>
    /// Adds the balances the snapshot sees, and fails unless it sees each account exactly once.
    /// </summary>
    internal long ReadTotal(TransactionSnapshot snapshot)
    {
        long total = 0;
        for (int account = 0; account < Accounts; account++)
        {
            total += Find(snapshot, account).Balance;
        }

        return total;
    }

    /// <summary>
    /// Counts the records stored for the account, visible or not.
    /// </summary>
    internal int CountVersions(int account)
    {
        int count = 0;
        foreach (ulong location in Locations(account))
        {
            if (TryRead(location, account, out _)) { count++; }
        }

        return count;
    }

    /// <summary>
    /// Locks two accounts and moves an amount between them.
    /// </summary>
    /// <returns>
    /// False, with nothing changed, when a transaction the writer's fixed snapshot does not see changed
    /// an account first, when a deadlock chose the writer, or when the writer ended while it waited.
    /// </returns>
    internal async ValueTask<bool> TryTransferAsync(TransactionContext writer, int from, int to, long amount, CancellationToken cancellationToken)
    {
        try
        {
            await Coordinator.LockManager.AcquireAsync(writer.Sequence, Resource(from), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);
            await Coordinator.LockManager.AcquireAsync(writer.Sequence, Resource(to), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);
        }
        catch (TransactionDeadlockException)
        {
            return false;
        }

        if (writer.State != TransactionState.Active)
        {
            Coordinator.LockManager.ReleaseAll(writer.Sequence);
            return false;
        }

        // A read-committed statement holds its horizon with a pin begun before it captures.
        bool isFixed = writer.IsolationLevel != IsolationLevel.ReadCommitted;
        var pin = isFixed ? null : await Coordinator.BeginSnapshotPinAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = writer.Snapshot;
            var source = Find(snapshot, from);
            var target = Find(snapshot, to);

            if (source.Deleter != TransactionSequence.None || target.Deleter != TransactionSequence.None)
            {
                // Under the lock only a committed writer can have replaced the version, and a
                // snapshot captured after the grant must already see that writer.
                if (!isFixed)
                {
                    throw new InvalidOperationException("A snapshot captured after a lock grant misses the commit that released the lock: "
                        + source + ", " + target + ", minimum " + snapshot.Minimum + ", maximum " + snapshot.Maximum + ".");
                }

                return false;
            }

            await Coordinator.ApplyStatementAsync(writer, bracket =>
            {
                Replace(bracket, writer.Sequence, from, source, source.Balance - amount);
                Replace(bracket, writer.Sequence, to, target, target.Balance + amount);
                return 0;
            }, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            if (pin is not null) { await Coordinator.RollbackAsync(pin, CancellationToken.None).ConfigureAwait(false); }
        }
    }

    public void Dispose() => _storage.Dispose();

    private void Replace(StorageTransaction bracket, TransactionSequence writer, int account, Version version, long balance)
    {
        var (page, slot) = UndoTestStorage.Unpack(version.Location);
        _storage.Update(bracket, version.Location, RecordVersionStamp.WithDeleter(_storage.Read(version.Location).Span, writer));
        Coordinator.VersionStore.RecordTombstoned(writer, page, slot);

        var created = _storage.Insert(bracket, Encode(writer, account, balance));
        Coordinator.VersionStore.RecordCreated(writer, created.PageId, created.SlotIndex);
        ulong location = UndoTestStorage.Pack(created.PageId, created.SlotIndex);

        lock (_versions[account])
        {
            // Only this account's lock holder adds here, so a location whose record is gone or
            // belongs to another account now can leave the list.
            _versions[account].RemoveAll(candidate => candidate == location || !TryRead(candidate, account, out _));
            _versions[account].Add(location);
        }
    }

    private Version Find(TransactionSnapshot snapshot, int account)
    {
        Version? found = null;
        foreach (ulong location in Locations(account))
        {
            if (!TryRead(location, account, out var version) || !snapshot.IsVisible(version.Writer)
                || (version.Deleter != TransactionSequence.None && snapshot.IsVisible(version.Deleter)))
            {
                continue;
            }

            if (found is not null)
            {
                throw new InvalidOperationException("Account " + account + " has two visible versions: " + found + " and " + version + ".");
            }

            found = version;
        }

        return found ?? throw new InvalidOperationException("Account " + account + " has no visible version for minimum "
            + snapshot.Minimum + " and maximum " + snapshot.Maximum + ".");
    }

    private ulong[] Locations(int account)
    {
        lock (_versions[account])
        {
            return [.. _versions[account]];
        }
    }

    private bool TryRead(ulong location, int account, out Version version)
    {
        var (page, slot) = UndoTestStorage.Unpack(location);
        if (!_storage.TryReadRecord(page, slot, out var record) || record.Length != recordSize
            || BinaryPrimitives.ReadInt32LittleEndian(record.Span[RecordVersionStamp.HeaderSize..]) != account)
        {
            version = default;
            return false;
        }

        var (writer, deleter) = RecordVersionStamp.ReadStamps(record.Span);
        version = new Version(location, writer, deleter, BinaryPrimitives.ReadInt64LittleEndian(record.Span[(RecordVersionStamp.HeaderSize + 4)..]));
        return true;
    }

    private static byte[] Encode(TransactionSequence writer, int account, long balance)
    {
        byte[] record = new byte[recordSize];
        RecordVersionStamp.WriteWriter(record, writer);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(RecordVersionStamp.HeaderSize), account);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(RecordVersionStamp.HeaderSize + 4), balance);
        return record;
    }

    private readonly record struct Version(ulong Location, TransactionSequence Writer, TransactionSequence Deleter, long Balance);
}
