namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// Raised when a registration points to a root outside the supported format for
/// its index kind. The manager checks every supplied registration before attaching it.
/// </summary>
/// <remarks>
/// The index manager checks every existing tree's root page once, when
/// <see cref="BTreeIndexManager.Create"/> attaches it, and refuses the tree instead
/// of misreading it: there is no upgrade path for index pages (#1152). Model engines
/// raise the refusal from their database open, with this exception as the inner
/// exception and its coded message (<see cref="ErrorCode"/>) carried unchanged.
/// </remarks>
public sealed class IndexFormatException : IndexException
{
    /// <summary>
    /// The code that leads the message of every refusal: an index whose pages are in a
    /// page format this engine does not read.
    /// </summary>
    public const string ErrorCode = "CK06101";

    /// <summary>
    /// Initializes a new <see cref="IndexFormatException"/>.
    /// </summary>
    /// <param name="indexName">The index whose pages were refused.</param>
    /// <param name="objectId">The object the index belongs to.</param>
    /// <param name="rootPageId">The index's registered root page.</param>
    /// <param name="foundVersion">The page format found, or 0 when the page is no B-tree page of any known format.</param>
    public IndexFormatException(string indexName, ulong objectId, long rootPageId, int foundVersion)
        : base(Describe(indexName, objectId, rootPageId, foundVersion))
    {
        SupportedVersion = BTreeIndexManager.FormatVersion;
        IndexName = indexName;
        ObjectId = objectId;
        RootPageId = rootPageId;
        FoundVersion = foundVersion;
    }

    /// <summary>
    /// Gets the name of the index whose pages were refused.
    /// </summary>
    public string IndexName { get; }

    /// <summary>
    /// Gets the identity of the object the index belongs to.
    /// </summary>
    public ulong ObjectId { get; }

    /// <summary>
    /// Gets the registered root page of the index.
    /// </summary>
    public long RootPageId { get; }

    /// <summary>
    /// Gets the page format found on the root page, or 0 when the page is no B-tree
    /// page of a recognized format.
    /// </summary>
    public int FoundVersion { get; }

    /// <summary>
    /// Gets the supported page format for the refused index kind.
    /// </summary>
    public int SupportedVersion { get; }

    internal IndexFormatException(string indexName, ulong ownerId, long rootPageId, int foundVersion, int supportedVersion,
        string? messageTemplate = null)
        : base(string.Format(System.Globalization.CultureInfo.CurrentCulture, messageTemplate ?? ErrorMessages.PostingFormatRefused,
            ErrorCode, indexName, ownerId, rootPageId, foundVersion, supportedVersion))
    {
        IndexName = indexName;
        ObjectId = ownerId;
        RootPageId = rootPageId;
        FoundVersion = foundVersion;
        SupportedVersion = supportedVersion;
    }

    private static string Describe(string indexName, ulong objectId, long rootPageId, int foundVersion)
    {
        string subject = string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.FormatExceptionDescribeIndexFormat, ErrorCode, indexName, objectId);

        if (foundVersion == 0)
        {
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.IndexFormatExceptionDescribeIndex, subject, rootPageId, BTreeIndexManager.FormatVersion);
        }

        string remedy = foundVersion < BTreeIndexManager.FormatVersion
            ? ErrorMessages.FormatExceptionDescribeIndexFormat2
            : ErrorMessages.FormatExceptionDescribeIndexFormat3;

        return string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.IndexFormatExceptionDescribeIndex2, subject, foundVersion, BTreeIndexManager.FormatVersion, remedy);
    }
}
