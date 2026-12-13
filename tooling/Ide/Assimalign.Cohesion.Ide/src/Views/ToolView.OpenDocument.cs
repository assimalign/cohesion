using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Asks the shell to open an untitled document bound to a tool node.
/// </summary>
/// <param name="Language">Language identifier assigned by the tool.</param>
/// <param name="TargetNodeId">Target for future executions.</param>
/// <param name="InitialText">Initial document contents.</param>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(OpenDocumentView), "openDocument")]
public record OpenDocumentView(string Language, ToolNodeId TargetNodeId, string InitialText = "") : ToolView;
