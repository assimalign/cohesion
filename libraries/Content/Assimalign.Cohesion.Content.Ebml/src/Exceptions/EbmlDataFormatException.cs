using System;

namespace Assimalign.Cohesion.Content.Ebml;

/// <summary>
/// Reports an EBML failure with a format-independent code and absolute byte offset.
/// </summary>
public class EbmlDataFormatException : ContentFormatException
{
    /// <summary>
    /// Initializes an EBML failure with its classification and byte offset.
    /// </summary>
    /// <param name="message">The failure message.</param>
    /// <param name="errorCode">The failure classification.</param>
    /// <param name="position">The absolute byte position.</param>
    /// <param name="cause">An optional underlying exception.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="errorCode"/> is not a defined <see cref="ContentFormatErrorCode"/>.</exception>
    public EbmlDataFormatException(string message, ContentFormatErrorCode errorCode, long position, Exception? cause = null)
        : base(message, errorCode, position, cause) { }
}
