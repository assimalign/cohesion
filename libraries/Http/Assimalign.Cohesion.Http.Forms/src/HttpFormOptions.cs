using System.IO;

using Assimalign.Cohesion.Http.Internal;

namespace Assimalign.Cohesion.Http;

/// <summary>
/// Per-parse limits applied by <see cref="HttpFormFeature"/> when reading an
/// <c>application/x-www-form-urlencoded</c> or <c>multipart/form-data</c>
/// request body.
/// </summary>
/// <remarks>
/// The parser throws <see cref="HttpFormLimitExceededException"/> when a form exceeds
/// a configured limit and <see cref="InvalidDataException"/> when the form is malformed.
/// <see cref="HttpFormLimitExceededException.Limit"/> identifies the limit that was exceeded.
/// Crossing <see cref="MemoryBufferThreshold"/> moves an upload to disk and allows parsing to continue.
/// </remarks>
public class HttpFormOptions
{
    internal static readonly HttpFormOptions Default = new HttpFormOptions();

    /// <summary>
    /// Default value for <see cref="MemoryBufferThreshold"/>.
    /// Defaults to 65,536 bytes, which is approximately 64KB.
    /// </summary>
    public const int DefaultMemoryBufferThreshold = 1024 * 64;

    /// <summary>
    /// Default value for <see cref="MultipartBoundaryLengthLimit"/>.
    /// Defaults to 128 characters.
    /// </summary>
    public const int DefaultMultipartBoundaryLengthLimit = 128;

    /// <summary>
    /// Default value for <see cref="MultipartBodyLengthLimit"/>.
    /// Defaults to 134,217,728 bytes, which is approximately 128MB.
    /// </summary>
    public const long DefaultMultipartBodyLengthLimit = 1024 * 1024 * 128;

    /// <summary>
    /// The number of bytes an individual <c>multipart/form-data</c> file section
    /// is buffered in memory before it spills to a temporary file on disk. This
    /// bounds peak memory for large uploads without forcing every upload through
    /// the file system.
    /// Defaults to 65,536 bytes, which is approximately 64KB.
    /// </summary>
    public int MemoryBufferThreshold { get; set; } = DefaultMemoryBufferThreshold;

    /// <summary>
    /// The maximum number of URL-encoded values or multipart sections. Defaults to 1,024.
    /// Every multipart section counts, including file sections, repeated field names, and sections
    /// without a field name that would otherwise be skipped. The section that exceeds this limit
    /// is rejected before its body is consumed.
    /// Exceeding this limit throws <see cref="HttpFormLimitExceededException"/> with
    /// <see cref="HttpFormLimit.ValueCount"/> for URL-encoded values or
    /// <see cref="HttpFormLimit.MultipartSectionCount"/> for multipart sections.
    /// </summary>
    public int ValueCountLimit { get; set; } = HttpFormReader.DefaultValueCountLimit;

    /// <summary>
    /// The maximum length of a URL-encoded key before percent decoding. Defaults to 2,048 characters.
    /// The parser throws <see cref="HttpFormLimitExceededException"/> with
    /// <see cref="HttpFormLimit.KeyLength"/> when a key exceeds this limit.
    /// </summary>
    public int KeyLengthLimit { get; set; } = HttpFormReader.DefaultKeyLengthLimit;

    /// <summary>
    /// The maximum length of a URL-encoded value before percent decoding. Defaults to 4,194,304 characters.
    /// The parser throws <see cref="HttpFormLimitExceededException"/> with
    /// <see cref="HttpFormLimit.ValueLength"/> when a value exceeds this limit.
    /// </summary>
    public int ValueLengthLimit { get; set; } = HttpFormReader.DefaultValueLengthLimit;

    /// <summary>
    /// The maximum length of the multipart boundary identifier. Defaults to 128 characters.
    /// The parser throws <see cref="HttpFormLimitExceededException"/> with
    /// <see cref="HttpFormLimit.MultipartBoundaryLength"/> when the boundary exceeds this limit.
    /// </summary>
    public int MultipartBoundaryLengthLimit { get; set; } = DefaultMultipartBoundaryLengthLimit;

    /// <summary>
    /// The maximum number of headers in each multipart section. Defaults to 16.
    /// Headers with the same name are combined. The parser throws <see cref="HttpFormLimitExceededException"/>
    /// with <see cref="HttpFormLimit.MultipartHeadersCount"/> when a section exceeds this limit.
    /// </summary>
    public int MultipartHeadersCountLimit { get; set; } = HttpMultipartFormReader.DefaultHeadersCountLimit;

    /// <summary>
    /// The length limit for each multipart header block and each preamble line. Defaults to 16,384 bytes.
    /// The parser throws <see cref="HttpFormLimitExceededException"/> with
    /// <see cref="HttpFormLimit.MultipartHeadersLength"/> when either exceeds this limit
    /// or the entire preamble exceeds twice this limit.
    /// </summary>
    public int MultipartHeadersLengthLimit { get; set; } = HttpMultipartFormReader.DefaultHeadersLengthLimit;

    /// <summary>
    /// The maximum length of each multipart section body. Defaults to 134,217,728 bytes (128 MiB).
    /// The parser throws <see cref="HttpFormLimitExceededException"/> with
    /// <see cref="HttpFormLimit.MultipartBodyLength"/> when a section body exceeds this limit.
    /// </summary>
    public long MultipartBodyLengthLimit { get; set; } = DefaultMultipartBodyLengthLimit;
}
