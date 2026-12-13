namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Releases results retained for a panel.
/// </summary>
/// <param name="PanelId">Panel to close.</param>
public sealed record PanelClose(string PanelId);
