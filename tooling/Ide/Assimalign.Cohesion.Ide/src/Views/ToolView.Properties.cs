using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Displays the details of a selected item.
/// </summary>
/// <param name="Items">Name and value pairs in display order.</param>
public sealed record PropertiesView(IReadOnlyList<ToolProperty> Items) : ToolView;
