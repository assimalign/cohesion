using System.IO;

namespace Assimalign.Cohesion.Http;

/// <summary>
/// Thrown when a request form exceeds a configured <see cref="HttpFormOptions"/> limit.
/// </summary>
/// <remarks>
/// <para>
/// Form readers throw this exception directly when a limit is exceeded.
/// Web.Forms answers with <c>413 Content Too Large</c> (RFC 9110 §15.5.14).
/// A malformed form throws <see cref="InvalidDataException"/> and receives
/// <c>400 Bad Request</c>.
/// </para>
/// <para>
/// Use <see cref="Limit"/> for diagnostics. Exception messages can contain request input,
/// particularly when a custom <see cref="IHttpFormFeature"/> parses the body.
/// </para>
/// </remarks>
public sealed class HttpFormLimitExceededException : HttpException
{
    /// <summary>
    /// Initializes the exception with the configured limit that was exceeded and a message.
    /// </summary>
    /// <param name="limit">The limit category, independent of request input.</param>
    /// <param name="message">The message naming the limit and its configured value.</param>
    public HttpFormLimitExceededException(HttpFormLimit limit, string message)
        : base(message)
    {
        Limit = limit;
        Code = HttpErrorCode.ReadingError;
    }

    /// <summary>
    /// Gets the configured limit that was exceeded, independently of request input and message text.
    /// </summary>
    public HttpFormLimit Limit { get; }
}
