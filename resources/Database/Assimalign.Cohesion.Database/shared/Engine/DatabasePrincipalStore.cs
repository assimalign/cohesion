using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using PhysicalStorage = Assimalign.Cohesion.Database.Storage.Storage;

// Deviates from namespace-matches-assembly: this model-local helper is compiled
// from the Database root's shared source into each model assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// The principals stored in one database, and the role that a caller gets from them.
/// </summary>
/// <remarks>
/// <para>
/// Each principal is one record of a reserved owner in the database's own storage. The journal
/// covers it and a backup carries it, as every other record, and no statement can reach it.
/// </para>
/// <para>
/// A build reconciles declarations before serving requests. A running service can change one principal at a
/// time. A login reads the last complete, confirmed image without taking the writer lock.
/// </para>
/// <para>
/// A program declares the text of a password, and its record holds only a verifier of it. So
/// whether the two are the same takes a slow calculation for each declared password.
/// </para>
/// </remarks>
internal sealed class DatabasePrincipalStore
{
    /// <summary>
    /// The owner of the records. No model gives it to other data. Allocated owners count up from
    /// the start of each half of the range, and the last few owners of the range belong to single models.
    /// </summary>
    internal const ulong Owner = ulong.MaxValue - 255;

    private readonly PhysicalStorage _storage;
    private readonly Func<StorageTransaction, ulong, ReadOnlySpan<byte>, (PageId PageId, int SlotIndex)> _insert;
    private readonly Action<StorageTransaction, PageId, int> _delete;
    private readonly object _writer = new();
    private volatile Snapshot _current = null!;

    internal Snapshot Current => _current;

    private DatabasePrincipalStore(
        PhysicalStorage storage,
        Func<StorageTransaction, ulong, ReadOnlySpan<byte>, (PageId PageId, int SlotIndex)> insert,
        Action<StorageTransaction, PageId, int> delete)
    {
        _storage = storage;
        _insert = insert;
        _delete = delete;
    }

    /// <summary>
    /// Reads the principals of a database that is being opened or created.
    /// </summary>
    /// <param name="storage">The storage of the database.</param>
    /// <param name="insert">Adds a record of an owner to that storage.</param>
    /// <param name="delete">Removes a record from that storage.</param>
    /// <param name="declared">Names protected by this program, including on a reopen.</param>
    /// <exception cref="StorageCorruptionException">A record is damaged, or two of them have one name or one origin.</exception>
    internal static DatabasePrincipalStore Load(
        PhysicalStorage storage,
        Func<StorageTransaction, ulong, ReadOnlySpan<byte>, (PageId PageId, int SlotIndex)> insert,
        Action<StorageTransaction, PageId, int> delete,
        IEnumerable<DatabasePrincipalName>? declared = null)
    {
        var store = new DatabasePrincipalStore(storage, insert, delete);
        var stored = new List<StoredPrincipal>();
        var names = new HashSet<DatabasePrincipalName>();
        var origins = new HashSet<DatabasePrincipalOrigin>();
        using var records = storage.GetUnitIterator(Owner);
        while (records.MoveNext())
        {
            var record = records.Current;
            DatabasePrincipal? principal = null;
            Exception? failure = null;
            try
            {
                principal = Decode(record.Data.Span);
            }
            catch (Exception error) when (error is DatabaseTypeException or ArgumentException)
            {
                failure = error;
            }

            if (principal is null || !names.Add(principal.Name) || principal.Origin is { } origin && !origins.Add(origin))
            {
                throw new StorageCorruptionException(record.PageId, record.SlotIndex, EngineErrorMessages.PrincipalRecordInvalid, failure);
            }

            stored.Add(new StoredPrincipal(principal, record.PageId, record.SlotIndex));
        }

        store._current = new Snapshot(stored, declared?.ToFrozenSet() ?? FrozenSet<DatabasePrincipalName>.Empty);
        return store;
    }

    /// <summary>
    /// One complete, immutable image of the stored principals, their grants and the names
    /// the running program declares. Readers can keep the image across later publications.
    /// </summary>
    internal sealed class Snapshot
    {
        internal Snapshot(IEnumerable<StoredPrincipal> entries, FrozenSet<DatabasePrincipalName> declared)
        {
            Entries = entries.ToFrozenDictionary(entry => entry.Principal.Name);
            Roles = Entries.Values.Where(entry => entry.Principal.Origin is not null)
                .ToFrozenDictionary(entry => entry.Principal.Origin!.Value, entry => entry.Principal.Role);
            Declared = declared;
        }

        internal FrozenDictionary<DatabasePrincipalName, StoredPrincipal> Entries { get; }
        internal FrozenDictionary<DatabasePrincipalOrigin, DatabaseRole> Roles { get; }
        internal FrozenSet<DatabasePrincipalName> Declared { get; }

        internal DatabasePrincipal? Find(DatabasePrincipalName name)
            => Entries.TryGetValue(name, out var entry) ? entry.Principal : null;

        /// <summary>
        /// Finds the role of a caller that an authenticator has accepted: the highest one of the
        /// principals that stand for it or for one of its groups, or none.
        /// </summary>
        internal DatabaseRole FindRole(DatabaseAuthenticator authenticator, ClaimsPrincipal caller)
        {
            // This authenticator proves nobody. A program that uses it trusts every caller.
            if (ReferenceEquals(authenticator, DatabaseAuthenticator.AllowAll))
            {
                return DatabaseRole.Owner;
            }

            var roles = Roles;
            var highest = DatabaseRole.None;
            if (CallerClaims.FindSubject(caller) is { } subject)
            {
                highest = roles.GetValueOrDefault(new(DatabasePrincipalOriginKind.ExternalSubject, subject.Issuer, subject.Value));
            }

            foreach (Claim group in CallerClaims.FindGroups(caller))
            {
                var role = roles.GetValueOrDefault(new(DatabasePrincipalOriginKind.ExternalGroup, group.Issuer, group.Value));
                if (role > highest)
                {
                    highest = role;
                }
            }

            return highest;
        }
    }

    internal DatabaseRole FindRole(DatabaseAuthenticator authenticator, ClaimsPrincipal caller)
        => Current.FindRole(authenticator, caller);

    /// <summary>
    /// Begins the login of a client that wants to prove the password of a principal.
    /// </summary>
    /// <param name="name">The name that the client gives itself.</param>
    /// <remarks>
    /// A name without a password gets a login too. It never succeeds, but its salt stays the same
    /// at every try, as that of a stored password does, so a client cannot find out which names exist.
    /// </remarks>
    internal DatabasePasswordLogin BeginPasswordLogin(string name) => BeginPasswordLogin(name, Current);

    internal DatabasePasswordLogin BeginPasswordLogin(string name, Snapshot snapshot)
    {
        var principal = DatabasePrincipalName.IsValid(name, out _) ? snapshot.Find(name) : null;

        // The identity of the storage is random and no client learns it. Names ignore case, so the
        // salt does. A verifier is made up for every name, because the time would tell too.
        byte[] salt = HMACSHA256.HashData(_storage.Id.Value.ToByteArray(), Encoding.UTF8.GetBytes(name.ToUpperInvariant()))[..ScramSha256.SaltLength];
        var madeUp = DatabasePasswordVerifier.MakeUp(salt);
        return new DatabasePasswordLogin(principal, principal?.Password ?? madeUp);
    }

    /// <summary>
    /// Finds the first declared principal that is not stored as it is declared, or null.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    internal DatabasePrincipalBuilder? FindMissing(IReadOnlyList<DatabasePrincipalBuilder> declared, CancellationToken cancellationToken)
    {
        var stored = Current.Entries.Values.Select(entry => entry.Principal).ToHashSet();
        foreach (var principal in declared)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Resolve(principal) is not { } resolved || !stored.Contains(resolved))
            {
                return principal;
            }
        }

        return null;
    }

    /// <summary>
    /// Stores the declared principals in one transaction, and writes nothing when all of them are
    /// stored already.
    /// </summary>
    /// <param name="declaration">The principals that the program declares, each name and each origin once.</param>
    /// <param name="reportUndeclared">Takes each stored principal that the program does not declare. It stays.</param>
    /// <param name="cancellationToken">Observed before anything is written.</param>
    /// <remarks>
    /// A declared principal takes the place of the stored ones that have its name or its origin.
    /// Without the second rule a principal that got another name and a lower role would keep the
    /// higher role through its old name.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled; nothing was written.</exception>
    /// <exception cref="StorageException">The principals could not be written.</exception>
    internal void Apply(
        IReadOnlyList<DatabasePrincipalBuilder> declaration,
        Action<DatabasePrincipalName, DatabaseRole> reportUndeclared,
        CancellationToken cancellationToken)
    {
        var declared = new List<DatabasePrincipal>();
        foreach (var principal in declaration)
        {
            cancellationToken.ThrowIfCancellationRequested();
            declared.Add(Resolve(principal)
                ?? new DatabasePrincipal(principal.Name, principal.Role, Password: DatabasePasswordVerifier.Create(principal.Password!)));
        }

        var missing = declared.ToHashSet();
        var names = declared.Select(principal => principal.Name).ToFrozenSet();
        var origins = declared.Select(principal => principal.Origin).OfType<DatabasePrincipalOrigin>().ToHashSet();
        var kept = new List<StoredPrincipal>();
        var replaced = new List<StoredPrincipal>();
        foreach (var entry in Current.Entries.Values)
        {
            var principal = entry.Principal;
            if (missing.Remove(principal))
            {
                kept.Add(entry);
            }
            else if (names.Contains(principal.Name) || principal.Origin is { } origin && origins.Contains(origin))
            {
                replaced.Add(entry);
            }
            else
            {
                kept.Add(entry);
                if (!principal.ManagedAtRuntime) { reportUndeclared(principal.Name, principal.Role); }
            }
        }

        // Names and origins are unique on both sides, so without a missing one nothing is replaced.
        if (missing.Count == 0)
        {
            if (!Current.Declared.SetEquals(names)) { _current = new Snapshot(kept, names); }
            return;
        }

        Write(kept, replaced, declared.Where(missing.Contains), names, cancellationToken, waitForAdmission: true);
    }

    /// <summary>
    /// The outcome of a runtime change. Only <see cref="Result.Changed"/> changes storage or publishes an image.
    /// </summary>
    internal enum Result
    {
        /// <summary>
        /// The change committed and its complete image is visible.
        /// </summary>
        Changed,

        /// <summary>
        /// A principal already has this name, ignoring case.
        /// </summary>
        NameTaken,

        /// <summary>
        /// Another principal has the same issuer and subject or group.
        /// </summary>
        OriginTaken,

        /// <summary>
        /// No principal has this name.
        /// </summary>
        Missing,

        /// <summary>
        /// The running program declares this principal and protects it from change.
        /// </summary>
        Declared,

        /// <summary>
        /// An external principal cannot take a password.
        /// </summary>
        NoPassword,
    }

    /// <summary>
    /// Creates a runtime principal with a unique name and origin in one storage transaction.
    /// </summary>
    internal ValueTask<Result> Create(DatabasePrincipal principal, CancellationToken cancellationToken)
        => Change(principal.Name, principal, null, null, drop: false, cancellationToken);

    /// <summary>
    /// Changes an undeclared principal in one storage transaction, keeping omitted values.
    /// The running service takes over management of the principal.
    /// </summary>
    internal ValueTask<Result> Alter(DatabasePrincipalName name, DatabaseRole? role,
        DatabasePasswordVerifier? password, CancellationToken cancellationToken)
        => Change(name, null, role, password, drop: false, cancellationToken);

    /// <summary>
    /// Removes an undeclared principal in one storage transaction.
    /// </summary>
    internal ValueTask<Result> Drop(DatabasePrincipalName name, CancellationToken cancellationToken)
        => Change(name, null, null, null, drop: true, cancellationToken);

    private async ValueTask<Result> Change(DatabasePrincipalName name, DatabasePrincipal? create,
        DatabaseRole? role, DatabasePasswordVerifier? password, bool drop, CancellationToken cancellationToken)
    {
        var interlock = TransactionCheckpointInterlock.ForStorage(_storage);
        interlock.ThrowIfWriteNested();
        while (true)
        {
            try
            {
                lock (_writer)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var image = Current;
                    bool exists = image.Entries.TryGetValue(name, out var entry);
                    DatabasePrincipal? replacement = null;
                    if (create is not null)
                    {
                        if (exists) { return Result.NameTaken; }
                        if (create.Origin is { } origin && image.Roles.ContainsKey(origin)) { return Result.OriginTaken; }
                        replacement = create with { ManagedAtRuntime = true };
                    }
                    else
                    {
                        if (!exists) { return Result.Missing; }
                        if (image.Declared.Contains(name)) { return Result.Declared; }
                        if (!drop)
                        {
                            var previous = entry.Principal;
                            if (password is not null && previous.Password is null) { return Result.NoPassword; }
                            replacement = previous with
                            {
                                Role = role ?? previous.Role,
                                Password = password ?? previous.Password,
                                ManagedAtRuntime = true,
                            };
                        }
                    }

                    var kept = image.Entries.Values.Where(item => item.Principal.Name != name).ToList();
                    Write(kept, exists ? [entry] : [], replacement is null ? [] : [replacement],
                        image.Declared, cancellationToken, waitForAdmission: false);
                    return Result.Changed;
                }
            }
            catch (TransactionAdmissionCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A checkpoint pause raced the statement's admission. Release the writer before
                // waiting, then decide again against the image that wins the race.
                await interlock.WaitForAdmissionAsync(null, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void Write(List<StoredPrincipal> kept, IEnumerable<StoredPrincipal> replaced,
        IEnumerable<DatabasePrincipal> additions, FrozenSet<DatabasePrincipalName> names,
        CancellationToken cancellationToken, bool waitForAdmission)
    {
        const string operation = "DatabasePrincipals";
        StorageTransaction written;
        Snapshot next;
        bool appended = false;
        try
        {
            using (TransactionCheckpointInterlock.ForStorage(_storage).EnterIndependent(operation,
                cancellationToken: cancellationToken, waitForAdmission: waitForAdmission))
            using (var transaction = _storage.BeginTransaction(operation))
            {
                foreach (var entry in replaced) { _delete(transaction, entry.PageId, entry.SlotIndex); }
                foreach (var principal in additions)
                {
                    var (pageId, slotIndex) = _insert(transaction, Owner, Encode(principal));
                    kept.Add(new StoredPrincipal(principal, pageId, slotIndex));
                }
                // Construct everything before commit. Leave the physical gate before waiting
                // for durability, retaining the principal writer through publication.
                next = new Snapshot(kept, names);
                transaction.Commit(awaitDurability: _storage.CommitDurability != StorageCommitDurability.None
                    && !_storage.Journal.SupportsDurableFlush);
                appended = true;
                written = transaction;
            }
            written.ConfirmCommit();
            _current = next;
        }
        catch (StorageOfflineException offline) when (offline.CommitRecordWritten) { throw; }
        catch (Exception failure) when (appended)
        {
            _storage.TakeOffline(StorageOfflineCause.ProvisioningFailure, operation, failure);
            throw StorageOfflineException.CommitUnconfirmed(_storage.OfflineError!);
        }
    }

    // The principal as it has to be stored, with the stored verifier when it is one of the declared
    // password. Null when no verifier of that password is stored under the name.
    private DatabasePrincipal? Resolve(DatabasePrincipalBuilder declared)
    {
        if (DatabasePrincipalOrigin.Find(declared) is { } origin)
        {
            return new DatabasePrincipal(declared.Name, declared.Role, origin);
        }

        return Current.Find(declared.Name)?.Password is { } verifier && verifier.Matches(declared.Password!)
            ? new DatabasePrincipal(declared.Name, declared.Role, Password: verifier)
            : null;
    }

    // The zero prefix tells recovery and the version store that no transaction wrote the record.
    private static byte[] Encode(DatabasePrincipal principal)
    {
        var writer = new DatabaseKeyWriter()
            .AppendString(principal.Name, Collation.Binary)
            .AppendInt8((sbyte)principal.Role);
        if (principal.Origin is { } origin)
        {
            writer.AppendInt8((sbyte)origin.Kind)
                .AppendString(origin.Issuer, Collation.Binary)
                .AppendString(origin.Value, Collation.Binary);
        }
        else
        {
            var password = principal.Password!;
            writer.AppendInt8((sbyte)DatabasePrincipalOriginKind.Password)
                .AppendBinary(password.Salt)
                .AppendInt32(password.Rounds)
                .AppendBinary(password.StoredKey)
                .AppendBinary(password.ServerKey);
        }

        if (principal.ManagedAtRuntime) { writer.AppendInt8(1); }
        var fields = writer.WrittenSpan;
        byte[] record = new byte[RecordVersionStamp.HeaderSize + fields.Length];
        fields.CopyTo(record.AsSpan(RecordVersionStamp.HeaderSize));
        return record;
    }

    private static DatabasePrincipal? Decode(ReadOnlySpan<byte> record)
    {
        if (record[..RecordVersionStamp.HeaderSize].ContainsAnyExcept((byte)0))
        {
            return null;
        }

        // The builder has the rules of every part, so a record is held to those of a declaration. The
        // reader throws a DatabaseTypeException and the builder an ArgumentException, as a short record does.
        var reader = new DatabaseKeyReader(record[RecordVersionStamp.HeaderSize..]);
        var builder = new DatabasePrincipalBuilder(reader.ReadString(out _), (DatabaseRole)reader.ReadInt8());
        var kind = (DatabasePrincipalOriginKind)reader.ReadInt8();
        DatabasePasswordVerifier? password = null;
        switch (kind)
        {
            case DatabasePrincipalOriginKind.Password:
                password = new DatabasePasswordVerifier(reader.ReadBinary(), reader.ReadInt32(), reader.ReadBinary(), reader.ReadBinary());
                if (!password.IsValid) { return null; }
                break;
            case DatabasePrincipalOriginKind.ExternalSubject:
                builder.FromExternal(reader.ReadString(out _), reader.ReadString(out _));
                break;
            case DatabasePrincipalOriginKind.ExternalGroup:
                builder.FromExternalGroup(reader.ReadString(out _), reader.ReadString(out _));
                break;
            default:
                return null;
        }

        bool managedAtRuntime = !reader.IsAtEnd;
        if (managedAtRuntime && (reader.PeekType() != DatabaseType.Int8 || reader.ReadInt8() != 1 || !reader.IsAtEnd)) { return null; }
        return new DatabasePrincipal(builder.Name, builder.Role, DatabasePrincipalOrigin.Find(builder), password, managedAtRuntime);
    }

    internal readonly record struct StoredPrincipal(DatabasePrincipal Principal, PageId PageId, int SlotIndex);
}
