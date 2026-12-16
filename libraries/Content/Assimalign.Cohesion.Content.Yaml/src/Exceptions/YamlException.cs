using System;
using System.Globalization;

namespace Assimalign.Cohesion.Content.Yaml;

/// <summary>
/// Reports a YAML failure with its classification and location in the decoded source.
/// </summary>
public class YamlException : ContentFormatException
{
    /// <summary>
    /// Initializes a YAML failure with its classification and source location.
    /// </summary>
    /// <param name="message">The message describing the failure.</param>
    /// <param name="errorCode">The shared failure classification.</param>
    /// <param name="line">The one-based line at which the problem was detected.</param>
    /// <param name="column">The one-based UTF-16 column at which the problem was detected.</param>
    /// <param name="position">The zero-based UTF-16 offset in the original decoded source.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="errorCode"/> is not a defined <see cref="ContentFormatErrorCode"/>.</exception>
    public YamlException(string message, ContentFormatErrorCode errorCode, int line, int column, long position)
        : base(string.Format(CultureInfo.CurrentCulture, ErrorMessages.MalformedInputLocation, message, line, column), errorCode, position)
    {
        Line = line;
        Column = column;
    }

    /// <summary>
    /// Gets the one-based line at which the problem was detected.
    /// </summary>
    public int Line { get; }

    /// <summary>
    /// Gets the one-based UTF-16 column at which the problem was detected.
    /// </summary>
    public int Column { get; }

    internal static YamlException At(string message, ContentFormatErrorCode code, int line, int column, string source)
    {
        // Only failures scan the original source. Do not allocate an offset table for every
        // character merely to undo the parser's BOM removal and CR/CRLF normalization.
        var offset = source.Length > 0 && source[0] == '\uFEFF' ? 1 : 0;
        for (var currentLine = 1; currentLine < line && offset < source.Length; currentLine++)
        {
            while (offset < source.Length && source[offset] is not ('\r' or '\n')) { offset++; }
            if (offset < source.Length && source[offset++] == '\r' && offset < source.Length && source[offset] == '\n') { offset++; }
        }
        return new YamlException(message, code, line, column, Math.Min(source.Length, offset + (long)column - 1));
    }
}
