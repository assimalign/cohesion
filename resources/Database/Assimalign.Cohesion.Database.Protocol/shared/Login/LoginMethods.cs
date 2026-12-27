using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

// Deviates from the namespace-matches-assembly rule: the client and the five engines compile this
// file, so that both ends of a login read and write the same bytes.
namespace Assimalign.Cohesion.Database.Protocol;

/// <summary>
/// The ways to log in that a server accepts, and the one that a client answers with.
/// </summary>
/// <remarks>
/// The first challenge of a server is a count and that many names, in the order the server prefers.
/// The first answer of the client is one of these names and the data of that method. A challenge
/// without a payload asks for no method, and the payload of its answer is evidence for the
/// server's authenticator as it stands.
/// </remarks>
internal static class LoginMethods
{
    /// <summary>
    /// The method of an authenticator that the application supplies. It alone knows what the data means.
    /// </summary>
    internal const string Application = "application";

    /// <summary>
    /// The method of a password that the database has stored: <see cref="ScramSha256"/>.
    /// </summary>
    internal const string Password = "scram-sha-256";

    private const int maximumCount = 16;
    private const int maximumNameLength = 64;

    private static readonly SearchValues<byte> _nameBytes = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789-"u8);

    /// <summary>
    /// Encodes the challenge of a server that accepts the supplied methods.
    /// </summary>
    internal static byte[] EncodeChallenge(params ReadOnlySpan<string> methods)
    {
        var payload = new List<byte>();
        ProtocolPayload.WriteUInt16(payload, checked((ushort)methods.Length));
        foreach (string method in methods)
        {
            ProtocolPayload.WriteString(payload, method);
        }

        return [.. payload];
    }

    /// <summary>
    /// Reads the methods of a challenge, or returns false for a malformed one.
    /// </summary>
    internal static bool TryDecodeChallenge(ReadOnlySpan<byte> payload, out string[] methods)
    {
        methods = [];
        if (!BinaryPrimitives.TryReadUInt16BigEndian(payload, out ushort count) || count is 0 or > maximumCount)
        {
            return false;
        }

        string[] names = new string[count];
        int position = sizeof(ushort);
        for (int i = 0; i < names.Length; i++)
        {
            if (!TryReadName(payload, ref position, out string name) || names.AsSpan(0, i).Contains(name))
            {
                return false;
            }

            names[i] = name;
        }

        methods = names;
        return position == payload.Length;
    }

    /// <summary>
    /// Encodes the answer of a client that chose a method.
    /// </summary>
    internal static byte[] EncodeChoice(string method, ReadOnlySpan<byte> data)
    {
        var payload = new List<byte>();
        ProtocolPayload.WriteString(payload, method);
        payload.AddRange(data);
        return [.. payload];
    }

    /// <summary>
    /// Reads the method that a client chose and the data behind it, or returns false for a malformed answer.
    /// </summary>
    internal static bool TryDecodeChoice(ReadOnlyMemory<byte> payload, out string method, out ReadOnlyMemory<byte> data)
    {
        int position = 0;
        bool isRead = TryReadName(payload.Span, ref position, out method);
        data = isRead ? payload[position..] : default;
        return isRead;
    }

    private static bool TryReadName(ReadOnlySpan<byte> payload, ref int position, out string name)
    {
        name = string.Empty;
        var rest = payload[position..];
        if (!BinaryPrimitives.TryReadInt32BigEndian(rest, out int length) || length is < 1 or > maximumNameLength)
        {
            return false;
        }

        rest = rest[sizeof(int)..];
        if (length > rest.Length || rest[..length].ContainsAnyExcept(_nameBytes))
        {
            return false;
        }

        name = Encoding.ASCII.GetString(rest[..length]);
        position += sizeof(int) + length;
        return true;
    }
}
