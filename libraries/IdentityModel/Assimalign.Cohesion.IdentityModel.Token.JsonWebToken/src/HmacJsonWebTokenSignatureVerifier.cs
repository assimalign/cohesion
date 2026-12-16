using System;
using System.Security.Cryptography;

namespace Assimalign.Cohesion.IdentityModel.Token.JsonWebToken;

// Deviates from the internal-implementation rule per owner decision 59 (#1465): the implementation is public.
/// <summary>
/// Verifies HMAC-signed tokens (<c>HS256</c>/<c>HS384</c>/<c>HS512</c>) with a shared secret.
/// Compares the computed MAC with the decoded signature in fixed time.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("HmacJsonWebTokenSignatureVerifier")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class HmacJsonWebTokenSignatureVerifier : IJsonWebTokenSignatureVerifier
{
    private readonly byte[] _key;
    private readonly string? _keyId;

    private HmacJsonWebTokenSignatureVerifier(byte[] key, string? keyId)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length == 0)
        {
            throw new ArgumentException(ErrorMessages.HmacKeyRequired, nameof(key));
        }

        _key = (byte[])key.Clone();
        _keyId = keyId;
    }

    /// <summary>
    /// Creates a verifier for HMAC-signed tokens (<c>HS256</c>/<c>HS384</c>/<c>HS512</c>).
    /// </summary>
    /// <param name="key">The shared secret. The verifier copies the supplied bytes.</param>
    /// <param name="keyId">The exact <c>kid</c> to match, or <see langword="null" /> to accept any or no key identifier.</param>
    /// <returns>An HMAC JSON Web Token signature verifier.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="key" /> is empty.</exception>
    public static HmacJsonWebTokenSignatureVerifier Create(byte[] key, string? keyId = null)
        => new HmacJsonWebTokenSignatureVerifier(key, keyId);

    /// <inheritdoc />
    public bool CanVerify(string algorithm, string? keyId)
        => (algorithm is JoseAlgorithms.HS256 or JoseAlgorithms.HS384 or JoseAlgorithms.HS512) &&
           (_keyId is null || string.Equals(_keyId, keyId, StringComparison.Ordinal));

    /// <inheritdoc />
    public bool Verify(string algorithm, ReadOnlySpan<byte> signingInput, ReadOnlySpan<byte> signature)
    {
        Span<byte> computed = stackalloc byte[HMACSHA512.HashSizeInBytes];
        int written = algorithm switch
        {
            JoseAlgorithms.HS256 => HMACSHA256.HashData(_key, signingInput, computed),
            JoseAlgorithms.HS384 => HMACSHA384.HashData(_key, signingInput, computed),
            JoseAlgorithms.HS512 => HMACSHA512.HashData(_key, signingInput, computed),
            _ => -1,
        };

        return written > 0 && CryptographicOperations.FixedTimeEquals(computed[..written], signature);
    }

    private sealed class DebugView
    {
        public DebugView(HmacJsonWebTokenSignatureVerifier value)
        {
        }
    }
}
