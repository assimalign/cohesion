using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Displays execution status and diagnostics in order.
/// </summary>
/// <param name="Items">Messages to show.</param>
public sealed record MessagesView(IReadOnlyList<ToolMessage> Items) : ToolView;
