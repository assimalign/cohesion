namespace Assimalign.Cohesion.Ide;

/// <summary>Associates an editor document with a query target for this session.</summary>
/// <param name="Uri">Document URI used by the editor.</param>
/// <param name="ToolId">Tool that opened the document.</param>
/// <param name="Language">Query language id supplied by the tool.</param>
/// <param name="TargetNodeId">Opaque target of the query.</param>
public sealed record DocumentBind(string Uri, string ToolId, string Language, ToolNodeId TargetNodeId);
