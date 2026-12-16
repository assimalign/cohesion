using Microsoft.CodeAnalysis;

namespace Assimalign.Cohesion.SourceGeneration.OpenApi.Internal;

/// <summary>
/// Compiler diagnostics for OpenApi attributes and metadata providers. Attribute rules use the same
/// identifiers as the runtime mapper's <c>OpenApiMetadataDiagnosticCodes</c>.
/// </summary>
internal static class OpenApiGeneratorDiagnostics
{
    private const string Category = "OpenApi";

    internal static readonly DiagnosticDescriptor MissingPath = new(
        "COHOAPI0001",
        "OpenApi operation is missing a path",
        "The [OpenApiOperation] on '{0}' declares an empty path",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor AmbiguousSchema = new(
        "COHOAPI0002",
        "OpenApi body declares an ambiguous schema",
        "The body on '{0}' declares both a model type and an explicit schema reference; use one",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor PathParameterRequired = new(
        "COHOAPI0003",
        "OpenApi path parameter should be required",
        "Path parameter '{0}' is not marked required; it has been generated as required",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor AmbiguousExample = new(
        "COHOAPI0004",
        "OpenApi example declares conflicting values",
        "Example '{0}' declares both an embedded value and an external value",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor IncompleteApiKey = new(
        "COHOAPI0005",
        "OpenApi API key scheme is incomplete",
        "API key security scheme '{0}' requires both a parameter name and a location",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// An <c>[assembly: OpenApiMetadataProvider]</c> names a type the generated registry cannot construct.
    /// </summary>
    internal static readonly DiagnosticDescriptor UnusableProvider = new(
        "COHOAPI0006",
        "OpenApi metadata provider cannot be composed",
        "{0}",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    /// <summary>
    /// Resolves a descriptor by its id for reporting a captured <see cref="DiagnosticInfo"/>.
    /// </summary>
    /// <param name="id">The diagnostic id.</param>
    /// <returns>The matching descriptor, or the missing-path descriptor as a fallback.</returns>
    internal static DiagnosticDescriptor GetDescriptor(string id) => id switch
    {
        "COHOAPI0002" => AmbiguousSchema,
        "COHOAPI0003" => PathParameterRequired,
        "COHOAPI0004" => AmbiguousExample,
        "COHOAPI0005" => IncompleteApiKey,
        "COHOAPI0006" => UnusableProvider,
        _ => MissingPath
    };
}
