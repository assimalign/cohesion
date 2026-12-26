using System;


using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents;

/// <summary>
/// Options controlling the Document database server front-end: the transport
/// listener, the authenticator, and the DoS guardrails.
/// </summary>
/// <remarks>
/// The options deliberately carry no engine: servers are per-model and the
/// composition root supplies the single engine directly
/// (<see cref="DocumentDatabaseServer.Create"/>, or the
/// <c>engineBuilder.AddServer(configure)</c> and <c>engineBuilder.AddServer(factory)</c> builder verbs).
/// </remarks>
public sealed class DocumentDatabaseServerOptions : DatabaseServerOptions
{
    /// <summary>
    /// Gets or sets the peer-close wait after terminal output completes. Defaults to two seconds.
    /// Must be positive, finite, and at most 4,294,967,294 milliseconds.
    /// The shutdown drain budget remains the outer limit on all terminal I/O.
    /// </summary>
    public TimeSpan TerminalDrainLinger { get; set; } = TimeSpan.FromSeconds(2);

    internal void ValidateFor(DatabaseName engineName)
    {
        ValidateTimeout(AuthenticationTimeout, nameof(AuthenticationTimeout), "Documents", engineName, allowInfinite: true, allowZero: true);
        ValidateTimeout(IdleTimeout, nameof(IdleTimeout), "Documents", engineName, allowInfinite: true, allowZero: true);
        ValidateTimeout(ShutdownDrainTimeout, nameof(ShutdownDrainTimeout), "Documents", engineName);
        ValidateTimeout(TerminalDrainLinger, nameof(TerminalDrainLinger), "Documents", engineName);
        ValidateCommon("Documents", engineName);
    }

    /// <summary>
    /// Copies every option, so a server keeps settings its caller can no longer change: a later
    /// change to the caller's object (one an <c>AddServer(configure)</c> callback captured, say)
    /// never reaches a running server or bypasses the checks it was created with.
    /// </summary>
    /// <returns>A copy of these options; the listener and the authenticator are the same instances.</returns>
    internal DocumentDatabaseServerOptions Snapshot() => new()
    {
        Listener = Listener,
        Authenticator = Authenticator,
        AcceptPasswords = AcceptPasswords,
        MaxSessions = MaxSessions,
        AuthenticationTimeout = AuthenticationTimeout,
        IdleTimeout = IdleTimeout,
        ShutdownDrainTimeout = ShutdownDrainTimeout,
        TerminalDrainLinger = TerminalDrainLinger,
    };
}
