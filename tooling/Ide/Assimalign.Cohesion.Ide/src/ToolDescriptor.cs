using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Identifies a tool in the initialization result.
/// </summary>
/// <param name="Id">Stable tool identifier.</param>
/// <param name="Title">Sidebar title.</param>
/// <param name="Icon">Semantic icon identifier.</param>
/// <param name="Languages">Supported languages for query tools.</param>
public sealed record ToolDescriptor(
    string Id,
    string Title,
    string Icon,
    IReadOnlyList<QueryLanguage>? Languages = null);
