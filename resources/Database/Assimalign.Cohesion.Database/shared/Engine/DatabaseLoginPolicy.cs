using System;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;

// Deviates from namespace-matches-assembly: this model-local helper is compiled
// from the Database root's shared source into each model assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// How the clients of one server log in, as its options say.
/// </summary>
internal sealed class DatabaseLoginPolicy
{
    internal DatabaseLoginPolicy(DatabaseServerOptions options)
    {
        AcceptsPasswords = options.AcceptPasswords;
        Authenticator = options.Authenticator ?? (AcceptsPasswords ? null : DatabaseAuthenticator.AllowAll);
        if (AcceptsPasswords)
        {
            string[] methods = Authenticator is null ? [LoginMethods.Password] : [LoginMethods.Application, LoginMethods.Password];
            Methods = string.Join(", ", methods);
            Challenge = LoginMethods.EncodeChallenge(methods);
        }
    }

    internal bool AcceptsPasswords { get; }

    /// <summary>
    /// Gets the authenticator for clients that bring evidence of their own, or null on a server
    /// that only takes passwords.
    /// </summary>
    internal DatabaseAuthenticator? Authenticator { get; }

    /// <summary>
    /// Gets the server's first challenge. A server without passwords asks for no method, so its
    /// challenge has no payload.
    /// </summary>
    internal ReadOnlyMemory<byte> Challenge { get; }

    /// <summary>
    /// Gets the names of the accepted methods, for a refusal.
    /// </summary>
    internal string Methods { get; } = string.Empty;
}
