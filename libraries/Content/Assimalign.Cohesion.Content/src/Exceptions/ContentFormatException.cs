using System;

namespace Assimalign.Cohesion.Content;

/// <summary>
/// Reports malformed or unsupported content and format processing limits.
/// Use <see cref="ErrorCode"/> to identify the failure independently of the diagnostic message.
/// </summary>
public class ContentFormatException : ContentException
{
    /// <summary>
    /// Initializes a content format failure with its classification and any available source position.
    /// </summary>
    /// <param name="message">The message describing the failure.</param>
    /// <param name="errorCode">The format-independent failure classification.</param>
    /// <param name="position">The absolute byte or character offset, or <see langword="null"/> if unavailable.</param>
    /// <param name="innerException">The underlying failure, when present.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="errorCode"/> is not a defined <see cref="ContentFormatErrorCode"/>.</exception>
    public ContentFormatException(string message, ContentFormatErrorCode errorCode, long? position = null, Exception? innerException = null)
        : base(message, innerException!)
    {
        if (!Enum.IsDefined(errorCode))
        {
            throw new ArgumentOutOfRangeException(nameof(errorCode));
        }

        ErrorCode = errorCode;
        Position = position;
    }

    /// <summary>
    /// Gets the format-independent failure classification.
    /// </summary>
    public ContentFormatErrorCode ErrorCode { get; }

    /// <summary>
    /// Gets the absolute byte or character offset of the failure, or <see langword="null"/> if unavailable.
    /// </summary>
    public long? Position { get; }
}
