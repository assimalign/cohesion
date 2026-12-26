using System;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Security.Internal;

namespace Assimalign.Cohesion.Database.Security;

/// <summary>
/// Proves who a caller is during the wire-protocol authentication handshake.
/// </summary>
/// <remarks>
/// <para>
/// The server sends an authentication challenge after startup and passes the client's response
/// here together with the claimed principal and the database it wants. A derived authenticator
/// decides what the evidence bytes mean (password, token, certificate proof) in
/// <see cref="AuthenticateCoreAsync(string, string, ReadOnlyMemory{byte}, CancellationToken)"/>.
/// It says who the caller is, and not what the caller may do: the database decides that by the
/// caller's <see cref="DatabaseRole"/>. Role claims have no meaning to it.
/// </para>
/// <para>
/// The model servers call it and the application supplies it through the server options, so the
/// constructor is protected. The built-in <see cref="AllowAll"/> accepts every principal and is
/// intended for development and trusted-transport deployments only.
/// </para>
/// <para>
/// A server needs none for the passwords that its databases store. For those, set
/// <c>AcceptPasswords</c> in the server options.
/// </para>
/// </remarks>
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
public abstract class DatabaseAuthenticator
{
    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseAuthenticator"/> class.
    /// </summary>
    protected DatabaseAuthenticator()
    {
    }

    /// <summary>
    /// Gets an authenticator that accepts every principal without verifying any
    /// evidence — the MVP development posture. The caller's identity has the claimed name and no
    /// other claim, and only a blank name is refused. Production deployments supply a
    /// real implementation through the server options.
    /// </summary>
    public static DatabaseAuthenticator AllowAll { get; } = new AllowAllDatabaseAuthenticator();

    /// <summary>
    /// Verifies an authentication attempt.
    /// </summary>
    /// <param name="database">The database the session wants to bind to.</param>
    /// <param name="principal">The principal name the client claims.</param>
    /// <param name="evidence">The client's authentication response bytes; empty for trust-based methods.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>Who the caller is, or null when the attempt is refused.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="database"/> or <paramref name="principal"/> is null.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already canceled; the core is not called.</exception>
    /// <remarks>
    /// <para>
    /// A principal whose <see cref="ClaimsPrincipal.Identity"/> is not authenticated proves nobody,
    /// so the attempt is refused.
    /// </para>
    /// <para>
    /// While a listener takes the <c>Assimalign.Cohesion.Database.Security</c> event source, the
    /// verdict, or the core's failure, is written to it with the database and the principal; the
    /// evidence never is. A core that throws is not caught: the exception reaches the caller unchanged.
    /// </para>
    /// </remarks>
    public ValueTask<ClaimsPrincipal?> AuthenticateAsync(string database, string principal, ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(principal);
        cancellationToken.ThrowIfCancellationRequested();

        ValueTask<ClaimsPrincipal?> pending;
        Exception? thrown = null;
        try
        {
            pending = AuthenticateCoreAsync(database, principal, evidence, cancellationToken);
        }
        catch (Exception exception) when (DatabaseSecurityEventSource.CaptureFailure(exception, out thrown))
        {
            // Unreachable: the filter records the failure and declines it, so it propagates from
            // the core unchanged.
            throw;
        }
        finally
        {
            // Written once the core's own finally blocks released what they held: a core that
            // throws synchronously may do so inside its own lock.
            if (thrown is not null)
            {
                ReportFailure(database, principal, thrown);
            }
        }

        return pending.IsCompletedSuccessfully
            ? new ValueTask<ClaimsPrincipal?>(Complete(pending.Result, database, principal))
            : CompleteAsync(pending, database, principal);
    }

    /// <summary>
    /// Verifies an authentication attempt whose arguments <see cref="AuthenticateAsync"/> has
    /// checked.
    /// </summary>
    /// <param name="database">The database the session wants to bind to; never null.</param>
    /// <param name="principal">The principal name the client claims; never null.</param>
    /// <param name="evidence">The client's authentication response bytes; empty for trust-based methods.</param>
    /// <param name="cancellationToken">Cancellation token for the operation; not canceled when the call starts.</param>
    /// <returns>Who the caller is, or null when the attempt is refused.</returns>
    /// <remarks>
    /// Return null for a failed attempt; the server maps it to the wire's
    /// <c>AuthenticationFailed</c> error. Throw only for an infrastructure failure. Create the
    /// identity of an accepted caller with an authentication type, as in
    /// <c>new ClaimsIdentity(claims, "Password")</c>: without one it is not authenticated, and the
    /// attempt is refused.
    /// </remarks>
    protected abstract ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal, ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken);

    /// <summary>
    /// Refuses a principal that is not authenticated and writes the verdict to the event source.
    /// </summary>
    private ClaimsPrincipal? Complete(ClaimsPrincipal? caller, string database, string principal)
    {
        var accepted = caller is { Identity.IsAuthenticated: true } ? caller : null;
        DatabaseSecurityEventSource.Log.AuthenticationCompleted(this, database, principal, accepted);
        return accepted;
    }

    /// <summary>
    /// Awaits a verdict that did not complete synchronously and completes it, or writes the core's
    /// failure to the event source.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ClaimsPrincipal?> CompleteAsync(ValueTask<ClaimsPrincipal?> pending, string database, string principal)
    {
        ClaimsPrincipal? caller;
        Exception? thrown = null;
        try
        {
            caller = await pending.ConfigureAwait(false);
        }
        catch (Exception exception) when (DatabaseSecurityEventSource.CaptureFailure(exception, out thrown))
        {
            // Unreachable: the filter records the failure and declines it.
            throw;
        }
        finally
        {
            if (thrown is not null)
            {
                ReportFailure(database, principal, thrown);
            }
        }

        return Complete(caller, database, principal);
    }

    /// <summary>
    /// Writes a failure of the core to the event source. A cancellation is not a failure and is not
    /// written.
    /// </summary>
    private void ReportFailure(string database, string principal, Exception exception)
    {
        if (exception is not OperationCanceledException)
        {
            DatabaseSecurityEventSource.Log.AuthenticationFailed(this, database, principal, exception);
        }
    }
}
