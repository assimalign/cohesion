using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.IdentityHub.Internal;

namespace Assimalign.Cohesion.IdentityHub;

/// <summary>
/// The app registrations of an identity hub: a fixed set defined in code, served locked, over
/// the registrations kept in an <see cref="IIdentityHubStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>The registrations defined in code never reach the store.</b> They are held by the
/// registry, are the same on every node that runs the same code, and are gone when the code
/// that defines them is. Stored registrations live in the <c>apps</c> record set, which
/// keeps each audience unique across them.
/// </para>
/// <para>
/// <b>Code wins.</b> A stored registration with the identifier of one defined in code is not
/// served by <see cref="FindAsync"/>, <see cref="FindByAudienceAsync"/>, or
/// <see cref="ListAsync"/>, and a write may not claim an audience code already exposes. Such a
/// stored registration is left in the store: it is served again if the code that shadows it is
/// removed, and until then its audiences stay taken among stored registrations.
/// </para>
/// <para>
/// <b>That is also how code adopts a registration created at run time.</b> An identifier
/// derived with <see cref="IdentityAppId.FromName"/> is the same wherever the name is used,
/// so a registration stored under a name is shadowed by the first deployment whose code defines
/// that name. The registration from code is served whole: nothing of the stored one, a secret
/// issued to it included, carries over.
/// </para>
/// <para>
/// The registry holds no connection of its own, does not own the store, and is safe for
/// concurrent use when the store is.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// IdentityAppRegistry registry = IdentityAppRegistry.Create(store,
/// [
///     IdentityApp.Create(new()
///     {
///         Id = IdentityAppId.FromName("orders-api"),
///         Audiences = { "api://orders" },
///         Scopes = { IdentityAppScope.Create("orders.read") },
///     }),
///     IdentityApp.Create(new()
///     {
///         Id = IdentityAppId.FromName("orders-web"),
///         Grants = IdentityAppGrants.AuthorizationCode | IdentityAppGrants.RefreshToken,
///         Redirects = { IdentityAppRedirect.Web("https://orders.example/signin") },
///         Permissions = { IdentityAppPermission.Delegated(IdentityAppId.FromName("orders-api"), "orders.read") },
///     }),
/// ]);
/// </code>
/// </example>
[DebuggerDisplay("{Locked.Count} locked")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class IdentityAppRegistry : IIdentityAppRegistry
{
    private const string lockedPrefix = "c";
    private const string storedPrefix = "s";

    private readonly IdentityHubRecordSet<IdentityApp> _stored;
    private readonly IdentityApp[] _locked;
    private readonly Dictionary<IdentityAppId, IdentityApp> _lockedById;
    private readonly Dictionary<IdentityAppAudience, IdentityApp> _lockedByAudience;

    private IdentityAppRegistry(
        IdentityHubRecordSet<IdentityApp> stored,
        IdentityApp[] locked,
        Dictionary<IdentityAppId, IdentityApp> lockedById,
        Dictionary<IdentityAppAudience, IdentityApp> lockedByAudience)
    {
        _stored = stored;
        _locked = locked;
        _lockedById = lockedById;
        _lockedByAudience = lockedByAudience;
        Locked = Array.AsReadOnly(locked);
    }

    /// <summary>
    /// Gets the registrations defined in code, in the order of their identifiers. Each is
    /// <see cref="IdentityApp.IsLocked"/>.
    /// </summary>
    public IReadOnlyList<IdentityApp> Locked { get; }

    /// <summary>
    /// Creates a registry over a store, with the registrations defined in code.
    /// </summary>
    /// <remarks>
    /// The registrations defined in code are checked against each other here, once, so a
    /// mistake in them stops the hub from starting instead of failing a request later: an
    /// identifier or an audience may appear once, and a permission one of them holds on another
    /// must name a scope, or a role open to applications, that the other exposes. A permission
    /// on a registration that is not defined in code is not checked: it may be stored.
    /// </remarks>
    /// <param name="store">The store that holds the registrations created at run time.</param>
    /// <param name="apps">The registrations defined in code, or <see langword="null"/> for none.</param>
    /// <returns>The registry.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="apps"/> holds a <see langword="null"/> registration, the same
    /// identifier or audience twice, or a permission another of them does not expose.
    /// </exception>
    public static IdentityAppRegistry Create(IIdentityHubStore store, IEnumerable<IdentityApp>? apps = null)
    {
        ArgumentNullException.ThrowIfNull(store);

        var byId = new Dictionary<IdentityAppId, IdentityApp>();
        var byAudience = new Dictionary<IdentityAppAudience, IdentityApp>();
        if (apps is not null)
        {
            foreach (IdentityApp app in apps)
            {
                if (app is null)
                {
                    throw new ArgumentException(ErrorMessages.RegistryAppRequired, nameof(apps));
                }

                IdentityApp locked = app.AsLocked();
                if (!byId.TryAdd(locked.Id, locked))
                {
                    throw new ArgumentException(
                        string.Format(CultureInfo.CurrentCulture, ErrorMessages.RegistryAppDuplicate, IdentityApp.Describe(locked)),
                        nameof(apps));
                }

                for (int index = 0; index < locked.Audiences.Count; index++)
                {
                    IdentityAppAudience audience = locked.Audiences[index];
                    if (!byAudience.TryAdd(audience, locked))
                    {
                        throw new ArgumentException(
                            string.Format(
                                CultureInfo.CurrentCulture,
                                ErrorMessages.RegistryAudienceDuplicate,
                                audience,
                                IdentityApp.Describe(byAudience[audience]),
                                IdentityApp.Describe(locked)),
                            nameof(apps));
                    }
                }
            }
        }

        var ordered = new IdentityApp[byId.Count];
        byId.Values.CopyTo(ordered, 0);
        // Guid's order is the ordinal order of the identifiers' text, which is the order a store
        // keeps the stored registrations' keys in.
        Array.Sort(ordered, static (left, right) => left.Id.Value.CompareTo(right.Id.Value));

        for (int index = 0; index < ordered.Length; index++)
        {
            IdentityApp holder = ordered[index];
            for (int position = 0; position < holder.Permissions.Count; position++)
            {
                IdentityAppPermission permission = holder.Permissions[position];
                if (byId.TryGetValue(permission.Resource, out IdentityApp? resource) && !resource.Exposes(permission))
                {
                    throw new ArgumentException(
                        string.Format(
                            CultureInfo.CurrentCulture,
                            permission.Kind is IdentityAppPermissionKind.Delegated
                                ? ErrorMessages.AppScopeUnknown
                                : ErrorMessages.AppRoleUnknown,
                            IdentityApp.Describe(holder),
                            permission.Name,
                            IdentityApp.Describe(resource)),
                        nameof(apps));
                }
            }
        }

        return new IdentityAppRegistry(
            IdentityHubRecordSet<IdentityApp>.Create(store, IdentityAppCodec.Instance),
            ordered,
            byId,
            byAudience);
    }

    /// <inheritdoc />
    public ValueTask<IdentityApp?> FindAsync(IdentityAppId id, CancellationToken cancellationToken = default)
    {
        if (id.Value == Guid.Empty)
        {
            throw new ArgumentException(ErrorMessages.AppIdRequired, nameof(id));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<IdentityApp?>(cancellationToken);
        }

        return _lockedById.TryGetValue(id, out IdentityApp? locked)
            ? new ValueTask<IdentityApp?>(locked)
            : FindStoredAsync(id, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IdentityApp?> FindByAudienceAsync(IdentityAppAudience audience, CancellationToken cancellationToken = default)
    {
        if (audience.Value is null)
        {
            throw new ArgumentException(ErrorMessages.AudienceRequired, nameof(audience));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<IdentityApp?>(cancellationToken);
        }

        return _lockedByAudience.TryGetValue(audience, out IdentityApp? locked)
            ? new ValueTask<IdentityApp?>(locked)
            : FindStoredByAudienceAsync(audience, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IdentityAppPage> ListAsync(
        int limit = IdentityAppPage.DefaultLimit,
        string? continuation = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IdentityAppPage.MaxLimit);
        if (continuation is { Length: 0 })
        {
            throw new ArgumentException(ErrorMessages.PageContinuationEmpty, nameof(continuation));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<IdentityAppPage>(cancellationToken);
        }

        // A continuation is "c<offset>" while registrations defined in code remain, and
        // "s<store token>" once the stored ones are being read ("s" alone starts them).
        int offset = 0;
        string? storeToken = null;
        bool readsStore = false;
        if (continuation is not null)
        {
            if (continuation.StartsWith(storedPrefix, StringComparison.Ordinal))
            {
                readsStore = true;
                storeToken = continuation.Length is 1 ? null : continuation[1..];
            }
            else if (!continuation.StartsWith(lockedPrefix, StringComparison.Ordinal) ||
                !int.TryParse(continuation.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out offset) ||
                offset < 1 ||
                offset >= _locked.Length)
            {
                return ValueTask.FromException<IdentityAppPage>(
                    IdentityHubStoreException.ContinuationInvalid(_stored.Name));
            }
        }

        var apps = new List<IdentityApp>();
        if (!readsStore)
        {
            int count = Math.Min(limit, _locked.Length - offset);
            for (int index = 0; index < count; index++)
            {
                apps.Add(_locked[offset + index]);
            }

            offset += count;
            if (offset < _locked.Length)
            {
                return new ValueTask<IdentityAppPage>(new IdentityAppPage(
                    apps,
                    string.Concat(lockedPrefix, offset.ToString(CultureInfo.InvariantCulture))));
            }

            if (apps.Count == limit)
            {
                return new ValueTask<IdentityAppPage>(new IdentityAppPage(apps, storedPrefix));
            }
        }

        return ListStoredAsync(apps, limit - apps.Count, storeToken, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IdentityAppWriteResult> TryAddAsync(IdentityApp app, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);

        return TryRefuse(app, out IdentityAppWriteResult refusal)
            ? new ValueTask<IdentityAppWriteResult>(refusal)
            : AddStoredAsync(app, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IdentityAppWriteResult> TryReplaceAsync(
        IdentityApp app,
        IdentityHubRecordVersion expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (expectedVersion.Value is null)
        {
            throw new ArgumentException(ErrorMessages.RecordVersionRequired, nameof(expectedVersion));
        }

        return TryRefuse(app, out IdentityAppWriteResult refusal)
            ? new ValueTask<IdentityAppWriteResult>(refusal)
            : ReplaceStoredAsync(app, expectedVersion, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IdentityAppWriteResult> TryRemoveAsync(
        IdentityAppId id,
        IdentityHubRecordVersion expectedVersion,
        CancellationToken cancellationToken = default)
    {
        if (id.Value == Guid.Empty)
        {
            throw new ArgumentException(ErrorMessages.AppIdRequired, nameof(id));
        }

        if (expectedVersion.Value is null)
        {
            throw new ArgumentException(ErrorMessages.RecordVersionRequired, nameof(expectedVersion));
        }

        return _lockedById.ContainsKey(id)
            ? new ValueTask<IdentityAppWriteResult>(IdentityAppWriteResult.Locked)
            : RemoveStoredAsync(id, expectedVersion, cancellationToken);
    }

    private bool TryRefuse(IdentityApp value, out IdentityAppWriteResult refusal)
    {
        if (_lockedById.ContainsKey(value.Id))
        {
            refusal = IdentityAppWriteResult.Locked;
            return true;
        }

        for (int index = 0; index < value.Audiences.Count; index++)
        {
            if (_lockedByAudience.ContainsKey(value.Audiences[index]))
            {
                refusal = IdentityAppWriteResult.AudienceConflict(value.Audiences[index]);
                return true;
            }
        }

        refusal = default;
        return false;
    }

    private async ValueTask<IdentityApp?> FindStoredAsync(IdentityAppId id, CancellationToken cancellationToken)
    {
        IdentityHubEntry<IdentityApp>? entry =
            await _stored.FindAsync(IdentityAppCodec.KeyOf(id), cancellationToken).ConfigureAwait(false);
        return entry?.Value.AsStored(entry.Version);
    }

    private async ValueTask<IdentityApp?> FindStoredByAudienceAsync(
        IdentityAppAudience audience,
        CancellationToken cancellationToken)
    {
        IdentityHubEntry<IdentityApp>? entry = await _stored
            .FindByIndexAsync(IdentityAppCodec.AudienceIndex, new IdentityHubRecordKey(audience.Value), cancellationToken)
            .ConfigureAwait(false);

        // A stored registration that code shadows is not served under any of its names.
        return entry is null || _lockedById.ContainsKey(entry.Value.Id)
            ? null
            : entry.Value.AsStored(entry.Version);
    }

    private async ValueTask<IdentityAppPage> ListStoredAsync(
        List<IdentityApp> apps,
        int limit,
        string? storeToken,
        CancellationToken cancellationToken)
    {
        IdentityHubEntryPage<IdentityApp> page = await _stored
            .QueryAsync(IdentityHubRecordQuery.All(limit, storeToken), cancellationToken)
            .ConfigureAwait(false);

        for (int index = 0; index < page.Entries.Count; index++)
        {
            IdentityHubEntry<IdentityApp> entry = page.Entries[index];
            if (!_lockedById.ContainsKey(entry.Value.Id))
            {
                apps.Add(entry.Value.AsStored(entry.Version));
            }
        }

        return new IdentityAppPage(
            apps,
            page.Continuation is null ? null : string.Concat(storedPrefix, page.Continuation));
    }

    private async ValueTask<IdentityAppWriteResult> AddStoredAsync(IdentityApp value, CancellationToken cancellationToken)
    {
        IdentityHubWriteResult result = await _stored.TryAddAsync(value, cancellationToken).ConfigureAwait(false);
        return result.Status switch
        {
            IdentityHubWriteStatus.Written => IdentityAppWriteResult.Written(result.Version),
            IdentityHubWriteStatus.KeyConflict => IdentityAppWriteResult.IdConflict,
            IdentityHubWriteStatus.IndexConflict => IdentityAppWriteResult.AudienceConflict(
                await FindTakenAudienceAsync(value, cancellationToken).ConfigureAwait(false)),
            _ => throw Unexpected(result.Status),
        };
    }

    private async ValueTask<IdentityAppWriteResult> ReplaceStoredAsync(
        IdentityApp value,
        IdentityHubRecordVersion expectedVersion,
        CancellationToken cancellationToken)
    {
        IdentityHubWriteResult result =
            await _stored.TryReplaceAsync(value, expectedVersion, cancellationToken).ConfigureAwait(false);
        return result.Status switch
        {
            IdentityHubWriteStatus.Written => IdentityAppWriteResult.Written(result.Version),
            IdentityHubWriteStatus.VersionConflict => IdentityAppWriteResult.VersionConflict,
            IdentityHubWriteStatus.IndexConflict => IdentityAppWriteResult.AudienceConflict(
                await FindTakenAudienceAsync(value, cancellationToken).ConfigureAwait(false)),
            _ => throw Unexpected(result.Status),
        };
    }

    private async ValueTask<IdentityAppWriteResult> RemoveStoredAsync(
        IdentityAppId id,
        IdentityHubRecordVersion expectedVersion,
        CancellationToken cancellationToken)
    {
        bool removed = await _stored
            .TryRemoveAsync(IdentityAppCodec.KeyOf(id), expectedVersion, cancellationToken)
            .ConfigureAwait(false);
        return removed ? IdentityAppWriteResult.Removed : IdentityAppWriteResult.VersionConflict;
    }

    /// <summary>
    /// Names the audience a refused write lost to another stored registration. The store reports
    /// only that a unique index entry was taken, so each audience is looked up; the answer is
    /// <see langword="default"/> when the other registration is gone again by then.
    /// </summary>
    private async ValueTask<IdentityAppAudience> FindTakenAudienceAsync(IdentityApp value, CancellationToken cancellationToken)
    {
        for (int index = 0; index < value.Audiences.Count; index++)
        {
            IdentityAppAudience audience = value.Audiences[index];
            IdentityHubEntry<IdentityApp>? holder = await _stored
                .FindByIndexAsync(IdentityAppCodec.AudienceIndex, new IdentityHubRecordKey(audience.Value), cancellationToken)
                .ConfigureAwait(false);
            if (holder is not null && holder.Value.Id != value.Id)
            {
                return audience;
            }
        }

        return default;
    }

    private IdentityHubStoreException Unexpected(IdentityHubWriteStatus status)
    {
        return new IdentityHubStoreException(
            IdentityHubErrorCode.Unknown,
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.StoreStatusUnexpected, _stored.Name, status))
        {
            Set = _stored.Name,
        };
    }

    private sealed class DebugView
    {
        private readonly IdentityAppRegistry _registry;

        public DebugView(IdentityAppRegistry registry)
        {
            _registry = registry;
        }

        public IReadOnlyList<IdentityApp> Locked => _registry.Locked;
    }
}
