using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Ide.Host.Internal;

internal sealed record LspInitialize(LspCapabilities Capabilities);
internal sealed record LspCapabilities(string PositionEncoding, LspSync TextDocumentSync,
    LspCompletionOptions CompletionProvider, bool HoverProvider, LspSemanticOptions SemanticTokensProvider);
internal sealed record LspSemanticOptions(LspLegend Legend, bool Full, bool Range);
internal sealed record LspLegend(string[] TokenTypes, string[] TokenModifiers);
internal sealed record LspTokenRequest(LspIdentifier TextDocument, LspRange? Range = null);
internal sealed record LspTokens(int[] Data);
internal sealed record LspSync(bool OpenClose, int Change);
internal sealed record LspCompletionOptions(string[] TriggerCharacters);
internal sealed record LspOpen(LspDocument TextDocument);
internal sealed record LspDocument(string Uri, string LanguageId, int Version, string Text);
internal sealed record LspChange(LspVersion TextDocument, LspContent[] ContentChanges);
internal sealed record LspVersion(string Uri, int Version);
internal sealed record LspContent(string Text);
internal sealed record LspClose(LspIdentifier TextDocument);
internal sealed record LspIdentifier(string Uri);
internal sealed record LspLocation(LspIdentifier TextDocument, LspPosition Position);
internal sealed record LspPosition(int Line, int Character);
internal sealed record LspRange(LspPosition Start, LspPosition End);
internal sealed record LspCompletions(bool IsIncomplete, LspItem[] Items);
internal sealed record LspItem(string Label, int Kind, string? Detail, string? InsertText);
internal sealed record LspHover(LspMarkup Contents, LspRange Range);
internal sealed record LspMarkup(string Kind, string Value);
internal sealed record LspDiagnostics(string Uri, int? Version, LspDiagnostic[] Diagnostics);
internal sealed record LspDiagnostic(LspRange Range, int Severity, string Message, string? Code, string Source);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(LspInitialize))]
[JsonSerializable(typeof(LspOpen))]
[JsonSerializable(typeof(LspChange))]
[JsonSerializable(typeof(LspClose))]
[JsonSerializable(typeof(LspLocation))]
[JsonSerializable(typeof(LspTokenRequest))]
[JsonSerializable(typeof(LspTokens))]
[JsonSerializable(typeof(LspCompletions))]
[JsonSerializable(typeof(LspHover))]
[JsonSerializable(typeof(LspDiagnostics))]
internal sealed partial class LanguageJsonContext : JsonSerializerContext;
