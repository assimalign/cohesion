using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Catalog;

public sealed partial class SqlCatalog
{
    private readonly Dictionary<string, ScriptSlot> _scripts = new(StringComparer.Ordinal);
    private SqlCatalogScriptState? _scriptState;
    private (PageId PageId, int SlotIndex)? _scriptStateLocation;

    /// <summary>Gets the immutable durable script receipts, including interrupted prefixes.</summary>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    public IReadOnlyList<SqlCatalogScript> Scripts
    {
        get { lock (_sync) { ThrowIfOffline(); return Array.AsReadOnly(_scripts.Values.Select(slot => slot.Value).ToArray()); } }
    }
    /// <summary>Gets the constant-time script-set reconciliation marker.</summary>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    public SqlCatalogScriptState? ScriptState
    {
        get { lock (_sync) { ThrowIfOffline(); return _scriptState; } }
    }

    /// <summary>
    /// Records a script's identity before any statements execute, or returns its matching durable receipt.
    /// </summary>
    /// <param name="name">The stable, case-sensitive script name.</param>
    /// <param name="contentHash">The SHA-256 of the exact UTF-8 script body.</param>
    /// <param name="statementCount">The parsed statement count.</param>
    /// <param name="cancellationToken">Cancels before the commit.</param>
    /// <returns>The matching durable receipt, initially with no completed statements or object claims.</returns>
    /// <exception cref="ArgumentException">A name, digest or statement count is invalid.</exception>
    /// <exception cref="SqlCatalogException">The script identity changed or the name exceeds the header limit.</exception>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask<SqlCatalogScript> BeginScriptAsync(
        string name,
        string contentHash,
        int statementCount,
        CancellationToken cancellationToken = default)
        => WriteAsync(() => BeginScriptAttempt(name, contentHash, statementCount, cancellationToken), cancellationToken);

    private SqlCatalogScript BeginScriptAttempt(
        string name,
        string contentHash,
        int statementCount,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (Writer())
        {
            ThrowIfOffline();
            var receipt = new SqlCatalogScript(name, contentHash, statementCount, 0, _ddlGeneration, _ddlGeneration);
            if (_scripts.TryGetValue(name, out var existing))
            {
                if (existing.Value.ContentHash != contentHash || existing.Value.StatementCount != statementCount)
                {
                    throw new SqlCatalogException("CS03201", ErrorMessages.ScriptIdentityChanged);
                }
                return existing.Value;
            }
            Write(0, cancellationToken, transaction =>
            {
                var slot = StageScript(transaction, receipt);
                return () =>
                {
                    _scripts[receipt.Name] = slot;
                };
            });
            return receipt;
        }
    }

    /// <summary>
    /// Completes one non-DDL statement after its read or independently committed data transaction succeeds.
    /// </summary>
    /// <param name="publication">The expected preceding receipt and catalog generation, with an empty expected object.</param>
    /// <param name="cancellationToken">Cancels before the commit.</param>
    /// <returns>A completed durable operation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="publication"/> is null.</exception>
    /// <exception cref="SqlCatalogException">The preceding state changed or the publication targets a DDL object.</exception>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask CompleteScriptStatementAsync(
        SqlCatalogScriptPublication publication,
        CancellationToken cancellationToken = default)
        => WriteAsync(() => CompleteScriptStatementAttempt(publication, cancellationToken), cancellationToken);

    private void CompleteScriptStatementAttempt(
        SqlCatalogScriptPublication publication,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publication);
        cancellationToken.ThrowIfCancellationRequested();
        lock (Writer())
        {
            ThrowIfOffline();
            ValidateScriptPublication(publication, string.Empty);
            Write(0, cancellationToken, transaction =>
            {
                var slot = StageScript(transaction, CreateScriptReceipt(publication, _ddlGeneration, string.Empty, false, false));
                return () =>
                {
                    _scripts[publication.Name] = slot;
                };
            });
        }
    }

    /// <summary>
    /// Saves the script-set marker after all declared scripts were reconciled.
    /// </summary>
    /// <param name="state">The compiled declaration digest and current generation.</param>
    /// <param name="cancellationToken">Cancels before the commit.</param>
    /// <returns>A completed durable operation.</returns>
    /// <exception cref="SqlCatalogException">The generation changed or the digest is invalid.</exception>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask SaveScriptStateAsync(
        SqlCatalogScriptState state,
        CancellationToken cancellationToken = default)
        => WriteAsync(() => SaveScriptStateAttempt(state, cancellationToken), cancellationToken);

    private void SaveScriptStateAttempt(
        SqlCatalogScriptState state,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        cancellationToken.ThrowIfCancellationRequested();
        lock (Writer())
        {
            ThrowIfOffline();
            if (state.Generation != _ddlGeneration || state.ContentHash.Length != 64 || !state.ContentHash.All(Uri.IsHexDigit))
            {
                throw new SqlCatalogException("CS03201", ErrorMessages.CatalogSaveScriptStateAsyncSqlCatalog);
            }
            Write(0, cancellationToken, transaction =>
            {
                var record = new DatabaseKeyWriter().AppendInt32(scriptStateRecordKind).AppendString(state.ContentHash, Collation.Binary).AppendInt64((long)state.Generation).ToArray();
                var location = _storage.Upsert(transaction, metadataOwner, _scriptStateLocation, record);
                return () =>
                {
                    _scriptStateLocation = location;
                    _scriptState = state;
                };
            });
        }
    }

    internal readonly record struct ScriptRecord(byte[] Data, (PageId PageId, int SlotIndex) Location);

    private sealed record ScriptSlot(SqlCatalogScript Value, ScriptRecord[] Records);

    private void LoadScript(List<ScriptRecord> parts)
    {
        // A heap scan is unordered. For one name the binary tuple sorts by digest,
        // section and ordinal. Decode still checks the entire key of every part.
        parts.Sort(static (left, right) => left.Data.AsSpan().SequenceCompareTo(right.Data));
        int index = 0;
        try
        {
            var receipt = ScriptReceiptCodec.Decode(parts.ConvertAll(static part => part.Data), out index);
            _scripts.Add(receipt.Name, new ScriptSlot(receipt,
                receipt.CompletedStatements == receipt.StatementCount ? [] : parts.ToArray()));
        }
        catch (SqlCatalogException error)
        {
            var location = parts[index].Location;
            throw CorruptRecord(location.PageId, location.SlotIndex, error);
        }
    }

    private ScriptSlot StageScript(StorageTransaction transaction, SqlCatalogScript receipt)
    {
        _scripts.TryGetValue(receipt.Name, out var existing);
        if (existing is not null && (existing.Value.ContentHash != receipt.ContentHash ||
            existing.Value.StatementCount != receipt.StatementCount || existing.Value.BaseGeneration != receipt.BaseGeneration ||
            existing.Value.CompletedStatements > receipt.CompletedStatements))
        {
            throw new SqlCatalogException("CS03201", ErrorMessages.ScriptPrefixRegressed);
        }
        var records = StageScriptRecords(transaction, receipt, existing?.Records ?? []);
        // Completed receipts are immutable. Keep encoded bytes only while a prefix can grow.
        return new ScriptSlot(receipt, receipt.CompletedStatements == receipt.StatementCount ? [] : records);
    }

    // The transaction belongs to the caller. No location in the published slot changes
    // until that transaction commits, including when a growing tail has to relocate.
    internal ScriptRecord[] StageScriptRecords(StorageTransaction transaction, SqlCatalogScript receipt,
        ScriptRecord[] previous)
    {
        var encoded = ScriptReceiptCodec.Encode(receipt);
        var next = new ScriptRecord[encoded.Count];
        int old = 0;
        for (int i = 0; i < encoded.Count; i++)
        {
            byte[] data = encoded[i];
            var key = ScriptReceiptCodec.Key(data);
            while (old < previous.Length && ScriptReceiptCodec.Key(previous[old].Data).CompareTo(key) < 0)
            {
                Delete(previous[old++]);
            }
            if (old < previous.Length && ScriptReceiptCodec.Key(previous[old].Data) == key)
            {
                var prior = previous[old++];
                next[i] = prior.Data.AsSpan().SequenceEqual(data) ? prior :
                    new ScriptRecord(data, _storage.Upsert(transaction, metadataOwner, prior.Location, data));
            }
            else
            {
                next[i] = new ScriptRecord(data, _storage.Insert(transaction, metadataOwner, data));
            }
        }
        while (old < previous.Length) { Delete(previous[old++]); }
        return next;

        void Delete(ScriptRecord record)
            => _storage.Delete(transaction, metadataOwner, record.Location.PageId, record.Location.SlotIndex);
    }

    // Check the generation and encoding before any independently committed effect.
    internal static void CheckScriptReceipt(SqlCatalogScriptPublication publication, string actualObject,
        ulong generationAdvance, bool createsObject = false)
    {
        if (publication.ExpectedGeneration > ulong.MaxValue - generationAdvance)
        { throw new SqlCatalogException("CS05042", ErrorMessages.CatalogCommitCatalogChangeSqlCatalog); }
        _ = ScriptReceiptCodec.Encode(CreateScriptReceipt(publication, publication.ExpectedGeneration + generationAdvance,
            actualObject, createsObject, false));
    }

    private void ValidateScriptPublication(SqlCatalogScriptPublication publication, string actualObject)
    {
        _scripts.TryGetValue(publication.Name, out var existing);
        var previous = existing?.Value;
        if (publication.ExpectedGeneration != _ddlGeneration ||
            !string.Equals(publication.ExpectedObject, actualObject, StringComparison.OrdinalIgnoreCase) ||
            !SameReceipt(previous, publication.Previous) || publication.CompletedStatements > publication.StatementCount ||
            previous is not null && (previous.Name != publication.Name || previous.ContentHash != publication.ContentHash ||
                previous.StatementCount != publication.StatementCount))
        {
            throw new SqlCatalogException("CS03201", ErrorMessages.ScriptPublicationMismatch);
        }
    }

    private static bool SameReceipt(SqlCatalogScript? actual, SqlCatalogScript? expected)
        => actual is null ? expected is null : expected is not null &&
            actual.Name == expected.Name && actual.ContentHash == expected.ContentHash &&
            actual.StatementCount == expected.StatementCount && actual.CompletedStatements == expected.CompletedStatements &&
            actual.BaseGeneration == expected.BaseGeneration && actual.Generation == expected.Generation &&
            actual.Objects.SequenceEqual(expected.Objects, StringComparer.Ordinal) &&
            actual.StatementObjects.SequenceEqual(expected.StatementObjects, StringComparer.Ordinal) &&
            actual.StatementParameterTypes.Count == expected.StatementParameterTypes.Count &&
            actual.StatementParameterTypes.Select((types, position) =>
                types.SequenceEqual(expected.StatementParameterTypes[position], StringComparer.Ordinal)).All(equal => equal);

    private void CommitScriptAbsence(SqlCatalogScriptPublication publication, string actualObject, CancellationToken cancellationToken)
    {
        ValidateScriptPublication(publication, actualObject);
        Write(0, cancellationToken, transaction =>
        {
            var script = StageScript(transaction, CreateScriptReceipt(publication, _ddlGeneration, actualObject, false, false));
            return () =>
            {
                _scripts[publication.Name] = script;
            };
        });
    }

    private static SqlCatalogScript CreateScriptReceipt(
        SqlCatalogScriptPublication publication,
        ulong generation,
        string actualObject,
        bool createsObject,
        bool reservationOnly,
        IReadOnlyList<string>? parameterTypes = null)
    {
        IReadOnlyList<string> objects = publication.Previous?.Objects ?? [];
        IReadOnlyList<string> statementObjects = publication.Previous?.StatementObjects ?? [];
        IReadOnlyList<IReadOnlyList<string>> statementParameterTypes = publication.Previous?.StatementParameterTypes ?? [];
        if (!reservationOnly)
        {
            statementObjects = statementObjects.Append(actualObject).ToArray();
            statementParameterTypes = statementParameterTypes.Append(parameterTypes ?? []).ToArray();
            if (createsObject)
            {
                objects = objects.Append(actualObject).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
        }
        return new SqlCatalogScript(publication.Name, publication.ContentHash, publication.StatementCount,
            publication.CompletedStatements - (reservationOnly ? 1 : 0), publication.BaseGeneration,
            generation, objects, statementObjects, statementParameterTypes);
    }

}
