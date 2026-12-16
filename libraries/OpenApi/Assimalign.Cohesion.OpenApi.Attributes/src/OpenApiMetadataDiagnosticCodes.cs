namespace Assimalign.Cohesion.OpenApi.Attributes;

/// <summary>
/// Diagnostic codes for OpenApi attribute metadata. <see cref="OpenApiAttributeMapper"/> and the
/// source generator use the same code for each rule they share.
/// </summary>
public static class OpenApiMetadataDiagnosticCodes
{
    /// <summary>
    /// An operation attribute declares an empty path.
    /// </summary>
    public const string MissingPath = "COHOAPI0001";

    /// <summary>
    /// A request body or response declares both a model type and an explicit schema reference.
    /// </summary>
    public const string AmbiguousSchema = "COHOAPI0002";

    /// <summary>
    /// A path parameter was not marked required and was corrected to required.
    /// </summary>
    public const string PathParameterRequired = "COHOAPI0003";

    /// <summary>
    /// An example declares both an embedded value and an external value.
    /// </summary>
    public const string AmbiguousExample = "COHOAPI0004";

    /// <summary>
    /// An API key security scheme is missing its parameter name or location.
    /// </summary>
    public const string IncompleteApiKey = "COHOAPI0005";

    /// <summary>
    /// An example declares neither an embedded value nor an external value.
    /// </summary>
    public const string EmptyExample = "COHOAPI0007";

    /// <summary>
    /// Two operations on the same method and path collide.
    /// </summary>
    public const string DuplicateOperation = "COHOAPI0008";
}
