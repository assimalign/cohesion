using System;
using System.Text;
using System.Text.Unicode;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;

/// <summary>
/// Converts the key of an entry between a text and the bytes that the client takes.
/// </summary>
internal static class KeyText
{
    // The default would write half of a surrogate pair as another character, so that two keys would be the same.
    private static readonly UTF8Encoding _encoding = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static ReadOnlyMemory<byte> Encode(string key) => _encoding.GetBytes(key);

    /// <summary>
    /// Reads a key.
    /// </summary>
    /// <param name="key">The key from the client.</param>
    /// <returns>The text, or <see langword="null"/> when the key is none. It belongs to somebody else then.</returns>
    public static string? Decode(ReadOnlyMemory<byte> key) => Utf8.IsValid(key.Span) ? _encoding.GetString(key.Span) : null;
}
