using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Client.Internal;

/// <summary>
/// The key derived from the password of one client. The derivation is slow on purpose, so all
/// connections of a pool share the key.
/// </summary>
internal sealed class PasswordKeyCache
{
    private readonly object _lock = new();
    private Entry? _entry;

    /// <summary>
    /// Gets the key for the salt and the rounds that the server has sent.
    /// </summary>
    /// <param name="password">The password.</param>
    /// <param name="salt">The salt of the password at the server.</param>
    /// <param name="rounds">The rounds of the password at the server.</param>
    /// <param name="cancellationToken">Ends the wait. The derivation goes on for the next login.</param>
    internal Task<byte[]> GetAsync(string password, byte[] salt, int rounds, CancellationToken cancellationToken)
    {
        Entry? entry;
        lock (_lock)
        {
            entry = _entry;
            if (entry is null || !entry.IsFor(password, salt, rounds))
            {
                _entry = entry = new Entry(password, salt, rounds);
            }
        }

        return entry.Key.WaitAsync(cancellationToken);
    }

    private sealed class Entry
    {
        private readonly string _password;
        private readonly byte[] _salt;
        private readonly int _rounds;

        internal Entry(string password, byte[] salt, int rounds)
        {
            _password = password;
            _salt = salt;
            _rounds = rounds;
            Key = Task.Run(() => ScramSha256.DeriveKey(password, salt, rounds));
        }

        internal Task<byte[]> Key { get; }

        internal bool IsFor(string password, byte[] salt, int rounds)
            => !Key.IsFaulted && _rounds == rounds && _password == password && _salt.AsSpan().SequenceEqual(salt);
    }
}
