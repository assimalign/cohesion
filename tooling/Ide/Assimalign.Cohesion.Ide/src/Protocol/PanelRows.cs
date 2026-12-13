namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Requests a slice of the retained result for a table.
/// </summary>
/// <param name="PanelId">Panel holding the result.</param>
/// <param name="TableId">Table within the panel.</param>
/// <param name="Offset">Zero-based first row.</param>
/// <param name="Count">Number of rows requested.</param>
public sealed record PanelRows(string PanelId, string TableId, int Offset, int Count);
