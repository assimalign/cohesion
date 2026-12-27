using System;
using System.Diagnostics;
using System.Security.Cryptography;

using Assimalign.Cohesion.Database.Protocol;

// Deviates from namespace-matches-assembly: this model-local helper is compiled
// from the Database root's shared source into each model assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// What a database stores of a password: enough to check a login, and not enough to log in.
/// </summary>
/// <remarks>
/// Two verifiers of one password differ, because each has a salt of its own. A declaration that
/// repeats the stored password keeps the stored verifier, so the same instance means the same password.
/// </remarks>
internal sealed class DatabasePasswordVerifier
{
    internal DatabasePasswordVerifier(byte[] salt, int rounds, byte[] storedKey, byte[] serverKey)
    {
        Salt = salt;
        Rounds = rounds;
        StoredKey = storedKey;
        ServerKey = serverKey;
    }

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal byte[] Salt { get; }

    internal int Rounds { get; }

    /// <summary>
    /// Gets the hash of the key that a client proves to have.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal byte[] StoredKey { get; }

    /// <summary>
    /// Gets the key with which the server proves that it knows the password.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal byte[] ServerKey { get; }

    /// <summary>
    /// Gets whether every part has a size and a number of rounds that a client accepts.
    /// </summary>
    internal bool IsValid => Salt.Length == ScramSha256.SaltLength
        && Rounds is >= ScramSha256.Rounds and <= ScramSha256.MaximumRounds
        && StoredKey.Length == ScramSha256.KeyLength
        && ServerKey.Length == ScramSha256.KeyLength;

    /// <summary>
    /// Creates the verifier of a new password. It is slow on purpose.
    /// </summary>
    internal static DatabasePasswordVerifier Create(string password)
        => Derive(password, RandomNumberGenerator.GetBytes(ScramSha256.SaltLength), ScramSha256.Rounds);

    /// <summary>
    /// Creates a verifier that no password matches, for a name that has none.
    /// </summary>
    internal static DatabasePasswordVerifier MakeUp(byte[] salt)
        => new(salt, ScramSha256.Rounds, RandomNumberGenerator.GetBytes(ScramSha256.KeyLength), RandomNumberGenerator.GetBytes(ScramSha256.KeyLength));

    /// <summary>
    /// Says whether this is the verifier of the password. It is slow on purpose.
    /// </summary>
    internal bool Matches(string password)
        => CryptographicOperations.FixedTimeEquals(Derive(password, Salt, Rounds).StoredKey, StoredKey);

    private static DatabasePasswordVerifier Derive(string password, byte[] salt, int rounds)
    {
        byte[] key = ScramSha256.DeriveKey(password, salt, rounds);
        return new DatabasePasswordVerifier(salt, rounds, ScramSha256.GetStoredKey(ScramSha256.GetClientKey(key)), ScramSha256.GetServerKey(key));
    }
}
