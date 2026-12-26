using System;
using System.Globalization;
using System.Net;
using System.Threading;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Security;

namespace Assimalign.Cohesion.Database;

/// <summary>Transport, authentication and session limits shared by the five model servers.</summary>
/// <remarks>Model leaves snapshot these settings at server creation. Listener ownership transfers
/// to the server, whose stop terminally disposes it.</remarks>
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
public abstract class DatabaseServerOptions
{
    /// <summary>Initializes the common server defaults.</summary>
    protected DatabaseServerOptions() { }

    /// <summary>Gets or sets the listener whose lifecycle transfers to the server.</summary>
    /// <remarks>Configure a listener before creating a server.</remarks>
    public IDuplexConnectionListener? Listener { get; set; }

    /// <summary>
    /// Gets or sets the authenticator for incoming sessions. On IP loopback and listeners
    /// without a network address (in-memory, named pipe, Unix domain socket),
    /// <see langword="null"/> selects <see cref="DatabaseAuthenticator.AllowAll"/>, unless
    /// <see cref="AcceptPasswords"/> is set.
    /// A non-loopback IP address or a <see cref="DnsEndPoint"/> requires an explicit
    /// authenticator or passwords. The server checks an inherited socket once the listener adopts it.
    /// Set <see cref="DatabaseAuthenticator.AllowAll"/> explicitly to accept every caller
    /// under the principal name they supply.
    /// </summary>
    /// <remarks>
    /// <see cref="DatabaseAuthenticator.AllowAll"/> makes every caller an owner. With any other
    /// authenticator a caller also needs a principal of the database that it opens, and is refused
    /// with <c>CK07107</c> without one. Declare principals with <c>AddPrincipal</c> on the builder of
    /// the database.
    /// </remarks>
    public DatabaseAuthenticator? Authenticator { get; set; }

    /// <summary>
    /// Gets or sets whether a client may log in with the name and the password of a principal of the
    /// database that it opens. Defaults to <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Declare such a principal with <see cref="DatabasePrincipalBuilder.FromPassword"/>. A login
    /// proves the password and never sends it. With an <see cref="Authenticator"/> beside it the
    /// client chooses how it logs in. Without one, passwords are the only way.
    /// </para>
    /// <para>
    /// Outside loopback the listener must encrypt its connections. Otherwise somebody who reads a
    /// login can try passwords against it without asking the server.
    /// </para>
    /// </remarks>
    public bool AcceptPasswords { get; set; }

    /// <summary>Gets or sets the maximum accepted concurrent sessions; defaults to 100.</summary>
    public int MaxSessions { get; set; } = 100;

    /// <summary>
    /// Gets or sets the unauthenticated connection timeout; defaults to ten seconds. A connection
    /// whose database is still being opened by then gets the same time once more, to authenticate,
    /// and is then refused.
    /// </summary>
    public TimeSpan AuthenticationTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets or sets the idle timeout; defaults to thirty minutes. InfiniteTimeSpan disables eviction.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Gets or sets the shutdown and terminal-I/O drain budget; defaults to thirty seconds.
    /// Must be positive, finite, and at most 4,294,967,294 milliseconds.</summary>
    public TimeSpan ShutdownDrainTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Checks a model snapshot's common requirements.</summary>
    /// <param name="model">The model's diagnostic name.</param>
    /// <param name="engineName">The engine the server fronts.</param>
    /// <exception cref="ArgumentException">Listener is missing or MaxSessions is not positive.</exception>
    /// <exception cref="DatabaseException">
    /// A non-loopback IP address or DNS name has no authenticator and no passwords (CK07103), or it
    /// has passwords without TLS (CK07109). Or the server accepts passwords beside
    /// <see cref="DatabaseAuthenticator.AllowAll"/> (CK07108).
    /// </exception>
    protected void ValidateCommon(string model, DatabaseName engineName)
    {
        if (MaxSessions <= 0)
        { throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ServerSessionLimitInvalid, model, engineName), nameof(MaxSessions)); }
        if (Listener is null)
        { throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ServerListenerRequired, model, engineName), nameof(Listener)); }
        if (AcceptPasswords && ReferenceEquals(Authenticator, DatabaseAuthenticator.AllowAll))
        {
            throw DatabaseException.CreateRootFailure("CK07108",
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.ServerPasswordsWithAllowAll, model, engineName));
        }

        // A FileHandleEndPoint can pass here because we check the adopted address again after bind.
        if (Listener.EndPoint is not { } endpoint ||
            endpoint is not DnsEndPoint && (endpoint is not IPEndPoint ip || IPAddress.IsLoopback(ip.Address)))
        {
            return;
        }

        if (Authenticator is null && !AcceptPasswords)
        {
            throw DatabaseException.CreateRootFailure("CK07103",
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.ServerAuthenticatorRequired, model, engineName, endpoint));
        }

        if (AcceptPasswords && Listener.Capabilities.Security != ConnectionSecurity.Tls)
        {
            throw DatabaseException.CreateRootFailure("CK07109",
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.ServerPasswordsWithoutTls, model, engineName, endpoint));
        }
    }

    /// <summary>Checks an existing model timer policy without changing its zero or infinite handling.</summary>
    /// <param name="value">The configured timeout.</param>
    /// <param name="option">The option name reported as ParamName.</param>
    /// <param name="model">The model's diagnostic name.</param>
    /// <param name="engineName">The engine the server fronts.</param>
    /// <param name="allowInfinite">Whether InfiniteTimeSpan is allowed.</param>
    /// <param name="allowZero">Whether zero is allowed.</param>
    /// <exception cref="ArgumentOutOfRangeException">The value violates the model's timer policy.</exception>
    protected static void ValidateTimeout(TimeSpan value, string option, string model, DatabaseName engineName,
        bool allowInfinite = false, bool allowZero = false)
    {
        if (allowInfinite && value == Timeout.InfiniteTimeSpan) { return; }
        if ((allowZero ? value >= TimeSpan.Zero : value > TimeSpan.Zero) && value.TotalMilliseconds <= uint.MaxValue - 1) { return; }
        string policy = allowInfinite
            ? allowZero ? ErrorMessages.ServerTimeoutNonnegativeOrInfinite : ErrorMessages.ServerTimeoutPositiveOrInfinite
            : ErrorMessages.ServerTimeoutPositiveFinite;
        throw new ArgumentOutOfRangeException(option, value,
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.ServerTimeoutInvalid, model, engineName, option, policy));
    }
}
