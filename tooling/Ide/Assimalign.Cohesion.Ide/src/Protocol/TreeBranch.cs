using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide;

/// <summary>Contains the immediate children of a tree item and any updated details for that item.</summary>
/// <param name="Children">The children in display order.</param>
/// <param name="Parent">The updated descriptor for the expanded item, when supplied by the tool.</param>
public sealed record TreeBranch(IReadOnlyList<ToolNode> Children, ToolNode? Parent = null);
