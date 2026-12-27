using System;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;

// Deviates from namespace-matches-assembly: this model-local helper is compiled
// from the Database root's shared source into each model assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// The server's side of one login with a password: <see cref="ScramSha256"/> over a stored verifier.
/// </summary>
/// <remarks>
/// <para>
/// The client's last message is the evidence, so this is an authenticator, and a login with a
/// password has the events that every other login has.
/// </para>
/// <para>
/// A name without a password gets the same answers as one with a password, up to the refusal. Only
/// the server's log says what was wrong.
/// </para>
/// </remarks>
internal sealed class DatabasePasswordLogin : DatabaseAuthenticator
{
    private const string authenticationType = "Password";
    private const string subjectClaim = "sub";

    private readonly DatabasePasswordVerifier _verifier;
    private string _header = string.Empty;
    private string _nonce = string.Empty;
    private string _clientFirst = string.Empty;
    private string _serverFirst = string.Empty;

    /// <summary>
    /// Initializes a login.
    /// </summary>
    /// <param name="principal">The stored principal with the name of the client, or null for an unknown name.</param>
    /// <param name="verifier">The verifier of its password, or one that no password matches.</param>
    internal DatabasePasswordLogin(DatabasePrincipal? principal, DatabasePasswordVerifier verifier)
    {
        Principal = principal;
        _verifier = verifier;
    }

    /// <summary>
    /// Gets the principal that the client claims to be. It is proven once <see cref="ServerFinal"/> exists.
    /// </summary>
    internal DatabasePrincipal? Principal { get; }

    /// <summary>
    /// Gets the server's own proof, which only a client with the right password gets.
    /// </summary>
    internal byte[]? ServerFinal { get; private set; }

    /// <summary>
    /// Answers the client's first message with the salt and the rounds of the password.
    /// </summary>
    /// <returns>False when the message is malformed.</returns>
    internal bool TryBegin(ReadOnlySpan<byte> clientFirst, out byte[] serverFirst)
    {
        serverFirst = [];
        if (!ScramSha256.TryReadClientFirst(clientFirst, out _header, out _clientFirst, out string clientNonce))
        {
            return false;
        }

        _nonce = clientNonce + ScramSha256.CreateNonce();
        _serverFirst = ScramSha256.WriteServerFirst(_nonce, _verifier.Salt, _verifier.Rounds);
        serverFirst = Encoding.UTF8.GetBytes(_serverFirst);
        return true;
    }

    /// <summary>
    /// Says why the login failed. Only the server's log may show it.
    /// </summary>
    internal string DescribeFailure(string database, string principal)
        => string.Format(CultureInfo.CurrentCulture, Principal switch
        {
            null => EngineErrorMessages.PrincipalUnknown,
            { Password: null } => EngineErrorMessages.PrincipalWithoutPassword,
            _ => EngineErrorMessages.PasswordUnproven,
        }, database, principal);

    /// <inheritdoc />
    protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(
        string database, string principal, ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken)
    {
        if (!ScramSha256.TryReadClientFinal(evidence.Span, _header, _nonce, out string clientFinal, out byte[] proof))
        {
            return ValueTask.FromResult<ClaimsPrincipal?>(null);
        }

        // The proof hides the client key behind a signature that only this conversation has.
        string conversation = ScramSha256.GetConversation(_clientFirst, _serverFirst, clientFinal);
        byte[] clientKey = ScramSha256.Combine(proof, _verifier.StoredKey, conversation);
        bool isProven = CryptographicOperations.FixedTimeEquals(ScramSha256.GetStoredKey(clientKey), _verifier.StoredKey);
        if (!isProven || Principal is null)
        {
            return ValueTask.FromResult<ClaimsPrincipal?>(null);
        }

        ServerFinal = Encoding.UTF8.GetBytes(ScramSha256.WriteServerFinal(ScramSha256.Sign(_verifier.ServerKey, conversation)));
        var subject = new Claim(subjectClaim, Principal.Name.Value, ClaimValueTypes.String, database);
        return ValueTask.FromResult<ClaimsPrincipal?>(new ClaimsPrincipal(
            new ClaimsIdentity([subject], authenticationType, nameType: subjectClaim, roleType: null)));
    }
}
