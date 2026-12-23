using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Catalog;

public sealed partial class SqlCatalog
{
    internal event Action<string>? FunctionInvalidated;

    // The immutable replacement and all its bindings are prepared before entering
    // the writer monitor. Only a confirmed catalog transaction can publish them.
    internal ValueTask ReplaceFunctionAsync(SqlCatalogFunction previous, SqlCatalogFunction replacement,
        SqlCatalogScriptPublication? publication, Action publish, CancellationToken cancellationToken,
        ulong? expectedGeneration = null)
        => WriteAsync(() => ReplaceFunctionAttempt(previous, replacement, publication, publish, cancellationToken, expectedGeneration), cancellationToken);

    private void ReplaceFunctionAttempt(SqlCatalogFunction previous, SqlCatalogFunction replacement,
        SqlCatalogScriptPublication? publication, Action publish, CancellationToken cancellationToken,
        ulong? expectedGeneration = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string key = replacement.Signature;
        byte[] record = EncodeDefinition(key, replacement, functionRecordKind, SqlCatalogJsonContext.Default.SqlCatalogFunction);
        lock (Writer())
        {
            ThrowIfOffline();
            if (expectedGeneration is { } generation && generation != DdlGeneration ||
                !_functions.TryGetValue(key, out var slot) || !ReferenceEquals(slot.Value, previous))
            { throw new SqlCatalogException("CS04064", ErrorMessages.FunctionReplacementConflict); }
            Write(0, cancellationToken, transaction =>
            {
                var location = _storage.Upsert(transaction, metadataOwner, slot.Location, record);
                var next = new DefinitionSlot<SqlCatalogFunction>(replacement, location);
                var publishChange = StageCatalogChange(transaction, publication: publication, actualObject: "F:" + key,
                    parameterTypes: replacement.ParameterTypes);
                return () =>
                {
                    publishChange();
                    _functions[key] = next;
                    publish();
                };
            });
        }
        FunctionInvalidated?.Invoke(key);
    }

    private const int functionRecordKind = 10;
    private const int domainRecordKind = 11;
    private readonly Dictionary<string, DefinitionSlot<SqlCatalogFunction>> _functions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DefinitionSlot<SqlCatalogDomain>> _domains = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets an immutable capture of the SQL function definitions.</summary>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    public IReadOnlyList<SqlCatalogFunction> Functions
    {
        get { lock (_sync) { ThrowIfOffline(); return Array.AsReadOnly(_functions.Values.Select(slot => slot.Value).ToArray()); } }
    }

    /// <summary>Gets an immutable capture of the SQL domain definitions.</summary>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    public IReadOnlyList<SqlCatalogDomain> Domains
    {
        get { lock (_sync) { ThrowIfOffline(); return Array.AsReadOnly(_domains.Values.Select(slot => slot.Value).ToArray()); } }
    }

    /// <summary>
    /// Publishes a new SQL function and advances the DDL generation atomically.
    /// </summary>
    /// <param name="function">The validated canonical definition.</param>
    /// <param name="cancellationToken">Cancels before publication.</param>
    /// <returns>A completed operation after the durable commit.</returns>
    /// <exception cref="ArgumentNullException">The definition is null.</exception>
    /// <exception cref="SqlCatalogException">The signature exists or the record is too large.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask CreateFunctionAsync(
        SqlCatalogFunction function,
        CancellationToken cancellationToken = default)
        => CreateFunctionCoreAsync(function, cancellationToken, publication: null);

    /// <summary>
    /// Publishes a new SQL function and advances the DDL generation atomically.
    /// </summary>
    /// <param name="function">The validated canonical definition.</param>
    /// <param name="publication">The expected statement target and exact preceding receipt and catalog generation, validated before commit. Claims are derived from this mutation.</param>
    /// <param name="cancellationToken">Cancels before publication.</param>
    /// <returns>A completed operation after the durable commit.</returns>
    /// <exception cref="ArgumentNullException">The definition is null.</exception>
    /// <exception cref="SqlCatalogException">The signature exists or the record is too large.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="publication"/> is null.</exception>
    /// <exception cref="SqlCatalogException">The target or preceding state does not match, the script identity changed, or the receipt exceeds the record limit.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask CreateFunctionAsync(
        SqlCatalogFunction function,
        SqlCatalogScriptPublication publication,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publication);
        return CreateFunctionCoreAsync(function, cancellationToken, publication);
    }

    private ValueTask CreateFunctionCoreAsync(
        SqlCatalogFunction function,
        CancellationToken cancellationToken,
        SqlCatalogScriptPublication? publication)
    {
        ArgumentNullException.ThrowIfNull(function);
        return CreateDefinitionAsync(_functions, function.Signature, function, functionRecordKind,
            SqlCatalogJsonContext.Default.SqlCatalogFunction, cancellationToken, publication, "F:" + function.Signature);
    }

    /// <summary>
    /// Publishes a new SQL domain and advances the DDL generation atomically.
    /// </summary>
    /// <param name="domain">The validated canonical definition.</param>
    /// <param name="cancellationToken">Cancels before publication.</param>
    /// <returns>A completed operation after the durable commit.</returns>
    /// <exception cref="ArgumentNullException">The definition is null.</exception>
    /// <exception cref="SqlCatalogException">The name exists or the record is too large.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask CreateDomainAsync(
        SqlCatalogDomain domain,
        CancellationToken cancellationToken = default)
        => CreateDomainCoreAsync(domain, cancellationToken, publication: null);

    /// <summary>
    /// Publishes a new SQL domain and advances the DDL generation atomically.
    /// </summary>
    /// <param name="domain">The validated canonical definition.</param>
    /// <param name="publication">The expected statement target and exact preceding receipt and catalog generation, validated before commit. Claims are derived from this mutation.</param>
    /// <param name="cancellationToken">Cancels before publication.</param>
    /// <returns>A completed operation after the durable commit.</returns>
    /// <exception cref="ArgumentNullException">The definition is null.</exception>
    /// <exception cref="SqlCatalogException">The name exists or the record is too large.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="publication"/> is null.</exception>
    /// <exception cref="SqlCatalogException">The target or preceding state does not match, the script identity changed, or the receipt exceeds the record limit.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask CreateDomainAsync(
        SqlCatalogDomain domain,
        SqlCatalogScriptPublication publication,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publication);
        return CreateDomainCoreAsync(domain, cancellationToken, publication);
    }

    private ValueTask CreateDomainCoreAsync(
        SqlCatalogDomain domain,
        CancellationToken cancellationToken,
        SqlCatalogScriptPublication? publication)
    {
        ArgumentNullException.ThrowIfNull(domain);
        return CreateDefinitionAsync(_domains, domain.Name, domain, domainRecordKind,
            SqlCatalogJsonContext.Default.SqlCatalogDomain, cancellationToken, publication, SqlObjectIdentity.Domain(domain.Name));
    }

    /// <summary>
    /// Drops a SQL function after the engine has checked ownership and dependencies.
    /// </summary>
    /// <param name="signature">The normalized overload identity.</param>
    /// <param name="cancellationToken">Cancels before publication.</param>
    /// <returns>A completed operation after the durable commit.</returns>
    /// <exception cref="SqlCatalogException">The signature does not exist.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask DropFunctionAsync(
        string signature,
        CancellationToken cancellationToken = default)
        => DropFunctionCoreAsync(signature, cancellationToken, publication: null, requestedParameterTypes: null);

    /// <summary>
    /// Drops a SQL function after the engine has checked ownership and dependencies.
    /// </summary>
    /// <param name="signature">The normalized overload identity.</param>
    /// <param name="parameterTypes">The ordered requested SQL type spellings already resolved by the caller to <paramref name="signature"/>, retaining equivalent domain aliases for receipt validation after reopen.</param>
    /// <param name="publication">The expected statement target and exact preceding receipt and catalog generation, validated before commit. Claims are derived from this mutation.</param>
    /// <param name="cancellationToken">Cancels before publication.</param>
    /// <returns>A completed operation after the durable commit.</returns>
    /// <exception cref="SqlCatalogException">The signature does not exist.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="publication"/> is null.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="parameterTypes"/> is null.</exception>
    /// <exception cref="ArgumentException">A requested parameter type is blank.</exception>
    /// <exception cref="SqlCatalogException">The target, parameter count or preceding state does not match, the script identity changed, or the receipt exceeds the record limit.</exception>
    /// <remarks>The SQL caller resolves the requested types, including native domains, to the normalized signature. The catalog validates the signature against the removed definition and records the requested spellings; it does not own the engine's native type registry.</remarks>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask DropFunctionAsync(
        string signature,
        IReadOnlyList<string> parameterTypes,
        SqlCatalogScriptPublication publication,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publication);
        ArgumentNullException.ThrowIfNull(parameterTypes);
        var requestedParameterTypes = Array.AsReadOnly(parameterTypes.ToArray());
        if (requestedParameterTypes.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogDropFunctionAsyncArgument, nameof(parameterTypes));
        }
        return DropFunctionCoreAsync(signature, cancellationToken, publication, requestedParameterTypes);
    }

    private ValueTask DropFunctionCoreAsync(
        string signature,
        CancellationToken cancellationToken,
        SqlCatalogScriptPublication? publication,
        IReadOnlyList<string>? requestedParameterTypes)
        => DropDefinitionAsync(_functions, signature, cancellationToken, publication, "F:" + signature, requestedParameterTypes);

    /// <summary>
    /// Drops a SQL domain after the engine has checked ownership and dependencies.
    /// </summary>
    /// <param name="name">The domain name.</param>
    /// <param name="cancellationToken">Cancels before publication.</param>
    /// <returns>A completed operation after the durable commit.</returns>
    /// <exception cref="SqlCatalogException">The name does not exist.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask DropDomainAsync(
        string name,
        CancellationToken cancellationToken = default)
        => DropDomainCoreAsync(name, cancellationToken, publication: null);

    /// <summary>
    /// Drops a SQL domain after the engine has checked ownership and dependencies.
    /// </summary>
    /// <param name="name">The domain name.</param>
    /// <param name="publication">The expected statement target and exact preceding receipt and catalog generation, validated before commit. Claims are derived from this mutation.</param>
    /// <param name="cancellationToken">Cancels before publication.</param>
    /// <returns>A completed operation after the durable commit.</returns>
    /// <exception cref="SqlCatalogException">The name does not exist.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="StorageOfflineException">The catalog is offline.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="publication"/> is null.</exception>
    /// <exception cref="SqlCatalogException">The target or preceding state does not match, the script identity changed, or the receipt exceeds the record limit.</exception>
    /// <exception cref="StorageTransactionException">The write would reenter an active operation on this catalog's storage.</exception>
    public ValueTask DropDomainAsync(
        string name,
        SqlCatalogScriptPublication publication,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publication);
        return DropDomainCoreAsync(name, cancellationToken, publication);
    }

    private ValueTask DropDomainCoreAsync(
        string name,
        CancellationToken cancellationToken,
        SqlCatalogScriptPublication? publication)
        => DropDefinitionAsync(_domains, name, cancellationToken, publication, SqlObjectIdentity.Domain(name));

    // Only statements already holding the retired type environment need the
    // pre-ALTER table descriptors. Keep the image alive exactly as long as
    // those bindings, without capturing a catalog on every ordinary query.
    internal sealed class EnumBinding
    {
        internal SqlCatalogSnapshot? RetiredImage { get; set; }
    }

    internal SqlCatalogSnapshot? RetiredEnumImage(EnumBinding binding)
    {
        lock (_sync) { return binding.RetiredImage; }
    }

    internal ValueTask AlterEnumAsync(SqlCatalogDomain previous, SqlCatalogDomain replacement, EnumBinding binding, ulong generation,
        SqlCatalogScriptPublication? publication, Action publish, CancellationToken cancellationToken)
        => WriteAsync(() => AlterEnumAttempt(previous, replacement, binding, generation, publication, publish, cancellationToken), cancellationToken);

    private void AlterEnumAttempt(SqlCatalogDomain previous, SqlCatalogDomain replacement, EnumBinding binding, ulong generation,
        SqlCatalogScriptPublication? publication, Action publish, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string name = previous.Name;
        bool changed = !ReferenceEquals(previous, replacement);
        byte[]? record = changed ? EncodeDefinition(name, replacement, domainRecordKind, SqlCatalogJsonContext.Default.SqlCatalogDomain) : null;
        lock (Writer())
        {
            ThrowIfOffline();
            if (_ddlGeneration != generation || !_domains.TryGetValue(name, out var slot) || !ReferenceEquals(slot.Value, previous))
            {
                throw new SqlCatalogException("CS04064", ErrorMessages.EnumAlterConflict);
            }

            // Keep descriptors held by older statements immutable. Only the kind 11
            // record changes on disk. A domain column also points at its base enum.
            var tables = new List<TableSlot>();
            if (changed)
            {
                foreach (var entry in _tables.Values)
                {
                    var table = entry.Table;
                    if (!table.Columns.Any(column => column.Enum == previous.Enum)) { continue; }
                    var columns = table.Columns.Select(column => column.Enum == previous.Enum
                        ? column.WithEnum(replacement.Enum!) : column).ToArray();
                    var updated = new SqlCatalogTable(table.ObjectId, table.Schema, table.Name, columns, table.PrimaryKeyColumns,
                        table.Owner, table.OwningSchema, table.Constraints, table.DroppedColumnOrdinals);
                    tables.Add(entry with { Table = updated });
                }
            }
            Write(0, cancellationToken, transaction =>
            {
                var next = record is null ? slot : new DefinitionSlot<SqlCatalogDomain>(replacement, _storage.Upsert(transaction, metadataOwner, slot.Location, record));
                // Joined readers check the identity of their table descriptors.
                // These versions still describe the same physical owners and layout.
                var before = changed ? CaptureSnapshot() : null;
                var publishChange = StageCatalogChange(transaction, publication: publication, actualObject: SqlObjectIdentity.Domain(name));
                return () =>
                {
                    publishChange();
                    binding.RetiredImage = before;
                    _domains[name] = next;
                    foreach (var entry in tables) { _tables[(entry.Table.Schema, entry.Table.Name)] = entry; }
                    publish();
                };
            }, keepVersions: tables.Select(entry => entry.Table).ToArray());
        }
    }

    internal ValueTask DropEnumsAsync(IReadOnlyList<string> names, string target,
        SqlCatalogScriptPublication? publication, CancellationToken cancellationToken)
        => WriteAsync(() => DropEnumsAttempt(names, target, publication, cancellationToken), cancellationToken);

    private void DropEnumsAttempt(IReadOnlyList<string> names, string target,
        SqlCatalogScriptPublication? publication, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (Writer())
        {
            ThrowIfOffline();
            Write(0, cancellationToken, transaction =>
            {
                foreach (string name in names)
                {
                    if (!_domains.TryGetValue(name, out var slot) || slot.Value.Enum is null)
                    {
                        throw new SqlCatalogException("CS01052", string.Format(System.Globalization.CultureInfo.CurrentCulture,
                            ErrorMessages.EnumTypeMissing, name));
                    }
                    _storage.Delete(transaction, metadataOwner, slot.Location.PageId, slot.Location.SlotIndex);
                }
                var publishChange = StageCatalogChange(transaction, publication: publication, actualObject: target);
                return () =>
                {
                    publishChange();
                    foreach (string name in names) { _domains.Remove(name); }
                };
            });
        }
    }

    private static byte[] EncodeDefinition<T>(string key, T value, int kind, JsonTypeInfo<T> typeInfo)
    {
        byte[] record = new DatabaseKeyWriter().AppendInt32(kind).AppendString(JsonSerializer.Serialize(value, typeInfo), Collation.Binary).ToArray();
        if (record.Length > maximumPayloadSize)
        {
            throw new SqlCatalogException("CS05042", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CreateDefinitionAsyncSqlCatalog, key, maximumPayloadSize));
        }
        return record;
    }

    private ValueTask CreateDefinitionAsync<T>(Dictionary<string, DefinitionSlot<T>> directory, string key, T value,
        int kind, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken, SqlCatalogScriptPublication? publication, string actualObject)
        => WriteAsync(() => CreateDefinitionAttempt(directory, key, value, kind, typeInfo, cancellationToken, publication, actualObject), cancellationToken);

    private void CreateDefinitionAttempt<T>(Dictionary<string, DefinitionSlot<T>> directory, string key, T value,
        int kind, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken, SqlCatalogScriptPublication? publication, string actualObject)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] record = EncodeDefinition(key, value, kind, typeInfo);

        lock (Writer())
        {
            ThrowIfOffline();
            if (directory.ContainsKey(key))
            {
                throw new SqlCatalogException(value is SqlCatalogFunction ? "CS03065" : "CS03050", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CreateDefinitionAsyncSqlCatalog2, key));
            }
            Write(0, cancellationToken, transaction =>
            {
                var location = _storage.Insert(transaction, metadataOwner, record);
                var publishChange = StageCatalogChange(transaction, publication: publication, actualObject: actualObject,
                    createsObject: value is SqlCatalogNamespace,
                    parameterTypes: value is SqlCatalogFunction function ? function.ParameterTypes : null);
                return () =>
                {
                    publishChange();
                    directory.Add(key, new DefinitionSlot<T>(value, location));
                    if (value is SqlCatalogNamespace) { _namespaceCapture = null; }
                };
            });
        }
    }

    private ValueTask DropDefinitionAsync<T>(Dictionary<string, DefinitionSlot<T>> directory, string key, CancellationToken cancellationToken,
        SqlCatalogScriptPublication? publication, string actualObject, IReadOnlyList<string>? requestedParameterTypes = null)
        => WriteAsync(() => DropDefinitionAttempt(directory, key, cancellationToken, publication, actualObject, requestedParameterTypes), cancellationToken);

    private void DropDefinitionAttempt<T>(Dictionary<string, DefinitionSlot<T>> directory, string key, CancellationToken cancellationToken,
        SqlCatalogScriptPublication? publication, string actualObject, IReadOnlyList<string>? requestedParameterTypes = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (Writer())
        {
            ThrowIfOffline();
            if (!directory.TryGetValue(key, out var slot))
            {
                throw new SqlCatalogException(typeof(T) == typeof(SqlCatalogFunction) ? "CS01009" : "CS01052", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CatalogDropDefinitionAsyncSqlCatalog, key));
            }
            if (slot.Value is SqlCatalogFunction function)
            {
                actualObject = "F:" + function.Signature;
                if (requestedParameterTypes is not null && requestedParameterTypes.Count != function.ParameterTypes.Count)
                {
                    throw new SqlCatalogException("CS03201", ErrorMessages.ScriptParameterCountMismatch);
                }
                requestedParameterTypes ??= function.ParameterTypes;
            }
            var dependentView = _views.Values.Select(value => value.Value).FirstOrDefault(view => view.Dependencies.Contains(actualObject, StringComparer.OrdinalIgnoreCase) || view.FunctionCalls.Contains(actualObject, StringComparer.OrdinalIgnoreCase));
            if (dependentView is not null) { RefuseViewDependency(dependentView); }
            Write(0, cancellationToken, transaction =>
            {
                _storage.Delete(transaction, metadataOwner, slot.Location.PageId, slot.Location.SlotIndex);
                var publishChange = StageCatalogChange(transaction, publication: publication, actualObject: actualObject,
                    parameterTypes: requestedParameterTypes);
                return () =>
                {
                    publishChange();
                    directory.Remove(key);
                };
            });
        }
        if (typeof(T) == typeof(SqlCatalogFunction)) { FunctionInvalidated?.Invoke(key); }
    }

    private void LoadDefinition(int kind, string json, (PageId PageId, int SlotIndex) location)
    {
        try
        {
            if (kind == functionRecordKind)
            {
                var value = JsonSerializer.Deserialize(json, SqlCatalogJsonContext.Default.SqlCatalogFunction)
                    ?? throw new SqlCatalogException("CS06059", ErrorMessages.SqlCatalogLoadDefinitionSqlCatalog);
                if (!_functions.TryAdd(value.Signature, new DefinitionSlot<SqlCatalogFunction>(value, location)))
                {
                    throw new SqlCatalogException("CS06059", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlCatalogLoadDefinitionSqlCatalog2, value.Signature));
                }

            }
            else
            {
                var value = JsonSerializer.Deserialize(json, SqlCatalogJsonContext.Default.SqlCatalogDomain)
                    ?? throw new SqlCatalogException("CS06059", ErrorMessages.SqlCatalogLoadDefinitionSqlCatalog3);
                if (value.Enum is { } definition && (definition.Name != value.Name || value.BaseType != "ENUM" ||
                    value.CheckExpression is not null || value.DefaultLiteral is not null || value.IsNotNull))
                {
                    throw new SqlCatalogException("CS06059", ErrorMessages.EnumCatalogInvalid);
                }
                if (!_domains.TryAdd(value.Name, new DefinitionSlot<SqlCatalogDomain>(value, location)))
                {
                    throw new SqlCatalogException("CS06059", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlCatalogLoadDefinitionSqlCatalog4, value.Name));
                }

            }
        }
        catch (Exception failure) when (failure is JsonException or ArgumentException)
        {
            throw new SqlCatalogException("CS06059", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlCatalogLoadDefinitionSqlCatalog5, failure.Message));
        }
    }

    private sealed record DefinitionSlot<T>(T Value, (PageId PageId, int SlotIndex) Location);
}
