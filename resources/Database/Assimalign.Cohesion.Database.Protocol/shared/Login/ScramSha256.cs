using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;

// Deviates from the namespace-matches-assembly rule: the client and the five engines compile this
// file, so that both ends of a login calculate the same proofs.
namespace Assimalign.Cohesion.Database.Protocol;

/// <summary>
/// The messages and the calculations of SCRAM-SHA-256 (RFC 5802 and RFC 7677), with which a client
/// and a server prove to each other that they know a password without sending it.
/// </summary>
/// <remarks>
/// <para>
/// The client opens with a nonce. The server adds its own and names the salt and the number of
/// rounds. The client sends a proof over the whole conversation, and the server answers with one.
/// </para>
/// <para>
/// Without channel binding, and the name in the client's first message has no meaning, because the
/// startup message has it already. An attribute that this side does not know is ignored behind the
/// known ones, as RFC 5802 asks, but not the mandatory extension <c>m</c>.
/// </para>
/// </remarks>
internal static class ScramSha256
{
    /// <summary>
    /// The rounds of a new password, and the fewest that either side accepts.
    /// </summary>
    internal const int Rounds = 600_000;

    /// <summary>
    /// The most rounds that either side accepts, so that a peer cannot keep it busy.
    /// </summary>
    internal const int MaximumRounds = 10_000_000;

    internal const int SaltLength = 16;
    internal const int KeyLength = SHA256.HashSizeInBytes;

    /// <summary>
    /// The header of a client that does not know channel binding.
    /// </summary>
    internal const string Header = "n,,";

    // The header of a client that knows channel binding and was not offered it.
    private const string unusedBindingHeader = "y,,";

    private const int maximumMessageLength = 2048;
    private const int nonceLength = 18;

    /// <summary>
    /// Creates this side's part of the nonce.
    /// </summary>
    internal static string CreateNonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(nonceLength));

    /// <summary>
    /// Derives the key of a password. It is slow on purpose.
    /// </summary>
    internal static byte[] DeriveKey(string password, ReadOnlySpan<byte> salt, int rounds)
        => Rfc2898DeriveBytes.Pbkdf2(password, salt, rounds, HashAlgorithmName.SHA256, KeyLength);

    internal static byte[] GetClientKey(ReadOnlySpan<byte> passwordKey) => HMACSHA256.HashData(passwordKey, "Client Key"u8);

    internal static byte[] GetServerKey(ReadOnlySpan<byte> passwordKey) => HMACSHA256.HashData(passwordKey, "Server Key"u8);

    /// <summary>
    /// Gets what a server stores in place of the client key: enough to check a proof, not to make one.
    /// </summary>
    internal static byte[] GetStoredKey(ReadOnlySpan<byte> clientKey) => SHA256.HashData(clientKey);

    /// <summary>
    /// Signs a conversation. The server proves with it that it knows the password.
    /// </summary>
    internal static byte[] Sign(ReadOnlySpan<byte> key, string conversation) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(conversation));

    /// <summary>
    /// Combines the client key with the signature of the stored key. The client makes its proof
    /// from the key, and the server gets the key back from the proof.
    /// </summary>
    internal static byte[] Combine(ReadOnlySpan<byte> clientKeyOrProof, ReadOnlySpan<byte> storedKey, string conversation)
    {
        byte[] result = Sign(storedKey, conversation);
        for (int i = 0; i < result.Length; i++)
        {
            result[i] ^= clientKeyOrProof[i];
        }

        return result;
    }

    /// <summary>
    /// Joins the three messages that both proofs are over.
    /// </summary>
    internal static string GetConversation(string clientFirst, string serverFirst, string clientFinal)
        => $"{clientFirst},{serverFirst},{clientFinal}";

    /// <summary>
    /// Writes the client's first message behind its header.
    /// </summary>
    internal static string WriteClientFirst(string nonce) => $"n=,r={nonce}";

    internal static bool TryReadClientFirst(ReadOnlySpan<byte> payload, out string header, out string message, out string nonce)
    {
        header = message = nonce = string.Empty;
        if (!TryReadText(payload, out string text)
            || !(text.StartsWith(Header, StringComparison.Ordinal) || text.StartsWith(unusedBindingHeader, StringComparison.Ordinal)))
        {
            return false;
        }

        header = text[..Header.Length];
        message = text[Header.Length..];
        var rest = message.AsSpan();
        if (!TryReadAttribute(ref rest, 'n', out _) || !TryReadNonce(ref rest, out var value) || !TryIgnoreExtensions(rest))
        {
            return false;
        }

        nonce = value.ToString();
        return true;
    }

    internal static string WriteServerFirst(string nonce, ReadOnlySpan<byte> salt, int rounds)
        => string.Create(CultureInfo.InvariantCulture, $"r={nonce},s={Convert.ToBase64String(salt)},i={rounds}");

    /// <summary>
    /// Reads the server's first message, whose nonce has to go on from the client's.
    /// </summary>
    internal static bool TryReadServerFirst(ReadOnlySpan<byte> payload, string clientNonce, out string message, out string nonce, out byte[] salt, out int rounds)
    {
        nonce = string.Empty;
        salt = [];
        rounds = 0;
        if (!TryReadText(payload, out message))
        {
            return false;
        }

        var rest = message.AsSpan();
        if (!TryReadNonce(ref rest, out var value) || value.Length <= clientNonce.Length || !value.StartsWith(clientNonce, StringComparison.Ordinal)
            || !TryReadAttribute(ref rest, 's', out var saltText) || !TryReadBytes(saltText, out salt) || salt.Length == 0
            || !TryReadAttribute(ref rest, 'i', out var roundsText) || !TryReadRounds(roundsText, out rounds)
            || !TryIgnoreExtensions(rest))
        {
            return false;
        }

        nonce = value.ToString();
        return true;
    }

    /// <summary>
    /// Writes the client's last message without the proof.
    /// </summary>
    internal static string WriteClientFinal(string header, string nonce)
        => $"c={Convert.ToBase64String(Encoding.ASCII.GetBytes(header))},r={nonce}";

    internal static string AddProof(string clientFinal, ReadOnlySpan<byte> proof) => $"{clientFinal},p={Convert.ToBase64String(proof)}";

    /// <summary>
    /// Reads the client's last message, which has to repeat the header and the whole nonce.
    /// </summary>
    internal static bool TryReadClientFinal(ReadOnlySpan<byte> payload, string header, string nonce, out string message, out byte[] proof)
    {
        message = string.Empty;
        proof = [];
        string expected = WriteClientFinal(header, nonce);
        if (!TryReadText(payload, out string text) || !text.StartsWith(expected, StringComparison.Ordinal))
        {
            return false;
        }

        int end = text.LastIndexOf(",p=", StringComparison.Ordinal);
        if (end < expected.Length || !TryReadBytes(text.AsSpan(end + 3), out proof) || proof.Length != KeyLength)
        {
            return false;
        }

        // What stands between the nonce and the proof are extensions.
        message = text[..end];
        var extensions = message.AsSpan(expected.Length);
        return extensions.IsEmpty || extensions[0] == ',' && extensions.Length > 1 && TryIgnoreExtensions(extensions[1..]);
    }

    internal static string WriteServerFinal(ReadOnlySpan<byte> signature) => $"v={Convert.ToBase64String(signature)}";

    internal static bool TryReadServerFinal(ReadOnlySpan<byte> payload, out byte[] signature)
    {
        signature = [];
        if (!TryReadText(payload, out string text))
        {
            return false;
        }

        var rest = text.AsSpan();
        return TryReadAttribute(ref rest, 'v', out var value) && TryReadBytes(value, out signature)
            && signature.Length == KeyLength && TryIgnoreExtensions(rest);
    }

    private static bool TryReadText(ReadOnlySpan<byte> payload, out string text)
    {
        bool isText = payload.Length is > 0 and <= maximumMessageLength && Utf8.IsValid(payload);
        text = isText ? Encoding.UTF8.GetString(payload) : string.Empty;
        return isText;
    }

    // Reads the attribute with that name and the comma to the next one. The last one has no comma.
    private static bool TryReadAttribute(ref ReadOnlySpan<char> rest, char name, out ReadOnlySpan<char> value)
    {
        value = default;
        if (rest.Length < 2 || rest[0] != name || rest[1] != '=')
        {
            return false;
        }

        int end = rest.IndexOf(',');
        if (end == rest.Length - 1)
        {
            return false;
        }

        value = end < 0 ? rest[2..] : rest[2..end];
        rest = end < 0 ? default : rest[(end + 1)..];
        return true;
    }

    private static bool TryReadNonce(ref ReadOnlySpan<char> rest, out ReadOnlySpan<char> nonce)
        => TryReadAttribute(ref rest, 'r', out nonce) && !nonce.IsEmpty && !nonce.ContainsAnyExceptInRange('!', '~');

    // The runtime also takes zeros in front of a number and zero characters behind it.
    private static bool TryReadRounds(ReadOnlySpan<char> text, out int rounds)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out rounds)
            && text.SequenceEqual(rounds.ToString(CultureInfo.InvariantCulture))
            && rounds is >= Rounds and <= MaximumRounds;

    // The runtime also takes base64 with white space in it or with bits that mean nothing.
    private static bool TryReadBytes(ReadOnlySpan<char> text, out byte[] bytes)
    {
        byte[] buffer = new byte[text.Length];
        bool isRead = Convert.TryFromBase64Chars(text, buffer, out int count) && text.SequenceEqual(Convert.ToBase64String(buffer, 0, count));
        bytes = isRead ? buffer[..count] : [];
        return isRead;
    }

    private static bool TryIgnoreExtensions(ReadOnlySpan<char> rest)
    {
        while (!rest.IsEmpty)
        {
            char name = rest[0];
            if (!char.IsAsciiLetter(name) || name == 'm' || !TryReadAttribute(ref rest, name, out var value) || value.IsEmpty || value.Contains('\0'))
            {
                return false;
            }
        }

        return true;
    }
}
