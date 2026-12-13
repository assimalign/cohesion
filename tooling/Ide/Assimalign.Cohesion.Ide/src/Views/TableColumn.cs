namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Describes how to present a column of display strings.
/// </summary>
/// <param name="Name">Column heading.</param>
/// <param name="TypeName">Source type name.</param>
/// <param name="Alignment">Horizontal alignment of the displayed values.</param>
public sealed record TableColumn(string Name, string TypeName, TableColumnAlignment Alignment = TableColumnAlignment.Left);
