using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Groups the ordered views that occupy a single IDE panel.
/// </summary>
/// <param name="Id">Session identifier used to replace, page or close this panel.</param>
/// <param name="Title">Panel title.</param>
/// <param name="Views">Views in display order.</param>
public sealed record ToolPanel(string Id, string Title, IReadOnlyList<ToolView> Views);
