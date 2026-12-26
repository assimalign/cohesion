using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;

namespace Assimalign.Cohesion.Database;

/// <summary>
/// The base of every authenticated client session on a server: the binding between a network
/// connection, an authenticated principal and an engine <see cref="DatabaseSession"/>.
/// </summary>
/// <remarks>
/// <para>
/// A server session exists from the moment its server accepts the connection, before the
/// handshake. Its <see cref="Id"/> is fixed then; the protocol version is negotiated during the
/// handshake (<see cref="SetNegotiatedVersion"/>) and the principal becomes known, with its
/// role, once authentication succeeds (<see cref="SetAuthenticatedPrincipal"/>),
/// each set once through a protected, non-virtual method. The engine session is the leaf's
/// (<see cref="DatabaseSession"/>, the one abstract public member, which a leaf may override
/// covariantly).
/// </para>
/// <para>
/// A leaf calls <see cref="ThrowIfNotPermitted"/> before it executes a request.
/// </para>
/// <para>
/// <b>Shape (concrete-types plan, phase 3, #1259).</b> The plan's constructor took the version and
/// principal too; neither is known when the server constructs a session, so the base takes them
/// when they are. The leaves live in the model assemblies and stay internal sealed, so the
/// constructor is <c>protected</c>.
/// </para>
/// </remarks>
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
public abstract class DatabaseServerSession : IAsyncDisposable
{
    private readonly Guid _id = Guid.NewGuid();
    private readonly object _sync = new();
    private ProtocolVersion _protocolVersion;
    private bool _negotiated;
    private Caller? _caller;

    /// <summary>
    /// Initializes a new server session with a new unique identifier, before its handshake.
    /// </summary>
    protected DatabaseServerSession()
    {
    }

    /// <summary>
    /// Gets the unique identifier of this server session.
    /// </summary>
    public Guid Id => _id;

    /// <summary>
    /// Gets the protocol version negotiated with the client, or the default value before the
    /// handshake negotiated one.
    /// </summary>
    public ProtocolVersion ProtocolVersion
    {
        get
        {
            lock (_sync)
            {
                return _protocolVersion;
            }
        }
    }

    /// <summary>
    /// Gets who the caller is, as the server's authenticator proved it, or null while
    /// authentication is still in progress.
    /// </summary>
    /// <remarks>
    /// <see cref="Role"/> says what the caller may do. The database does not read role claims, so
    /// <see cref="ClaimsPrincipal.IsInRole(string)"/> says nothing about its rights here.
    /// </remarks>
    public ClaimsPrincipal? Principal => Volatile.Read(ref _caller)?.Principal;

    /// <summary>
    /// Gets the role of the principal in the session's database, or
    /// <see cref="DatabaseRole.None"/> while authentication is still in progress.
    /// </summary>
    public DatabaseRole Role => Volatile.Read(ref _caller)?.Role ?? DatabaseRole.None;

    /// <summary>
    /// Gets the engine session this server session executes against, or null before startup
    /// completes.
    /// </summary>
    public abstract DatabaseSession? DatabaseSession { get; }

    /// <summary>
    /// Tears the session down: the leaf aborts its connection and waits for its pump to wind down.
    /// </summary>
    /// <returns>A task that completes once the session has wound down.</returns>
    public ValueTask DisposeAsync() => DisposeAsyncCore();

    /// <summary>
    /// Records the protocol version the handshake negotiated.
    /// </summary>
    /// <param name="version">The negotiated version.</param>
    /// <exception cref="InvalidOperationException">A version was already negotiated.</exception>
    protected void SetNegotiatedVersion(ProtocolVersion version)
    {
        lock (_sync)
        {
            if (_negotiated)
            {
                throw new InvalidOperationException(ErrorMessages.SessionSetNegotiatedVersionFailure);
            }

            _protocolVersion = version;
            _negotiated = true;
        }

        DatabaseEventSource.Log.ServerSessionNegotiated(this, version);
    }

    /// <summary>
    /// Records the principal authentication accepted, together with its role.
    /// </summary>
    /// <param name="claimedName">
    /// The name the client claimed. Messages and events show it for a principal without a name.
    /// </param>
    /// <param name="principal">Who the caller is.</param>
    /// <param name="role">The role of the principal in the session's database.</param>
    /// <exception cref="ArgumentNullException"><paramref name="claimedName"/> or <paramref name="principal"/> is null.</exception>
    /// <exception cref="InvalidOperationException">A principal was already authenticated.</exception>
    protected void SetAuthenticatedPrincipal(string claimedName, ClaimsPrincipal principal, DatabaseRole role)
    {
        ArgumentNullException.ThrowIfNull(claimedName);
        ArgumentNullException.ThrowIfNull(principal);
        var caller = new Caller(principal.Identity?.Name ?? claimedName, principal, role);
        if (Interlocked.CompareExchange(ref _caller, caller, null) is not null)
        {
            throw new InvalidOperationException(ErrorMessages.SetAuthenticatedPrincipalFailure);
        }

        DatabaseEventSource.Log.ServerSessionAuthenticated(this, caller.Name, role);
    }

    /// <summary>
    /// Refuses a request that needs a higher role than the session's principal has.
    /// </summary>
    /// <param name="required">The lowest role that may send the request.</param>
    /// <exception cref="DatabaseException">The role of the principal is below <paramref name="required"/>.</exception>
    protected void ThrowIfNotPermitted(DatabaseRole required)
    {
        if (Role < required)
        {
            throw DatabaseException.CreateRootFailure("CK07106",
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.RoleInsufficient, required, Volatile.Read(ref _caller)?.Name, Role));
        }
    }

    /// <summary>
    /// Aborts the leaf's connection and waits for its pump to wind down. Must be idempotent: the
    /// server's drain and the session's own disposal may both call it.
    /// </summary>
    /// <returns>A task that completes once the session has wound down.</returns>
    protected abstract ValueTask DisposeAsyncCore();

    // One object, set once, so nobody sees a principal without its role.
    private sealed record Caller(string Name, ClaimsPrincipal Principal, DatabaseRole Role);
}
