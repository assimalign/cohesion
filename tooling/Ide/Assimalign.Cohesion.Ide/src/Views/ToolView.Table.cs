using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Presents tabular data with a bounded first page for the IDE.
/// </summary>
/// <param name="Id">Table identifier within the panel.</param>
/// <param name="Columns">Column metadata in display order.</param>
/// <param name="Rows">Display strings in column order for each row.</param>
/// <param name="TotalRowCount">Count before retention and paging.</param>
/// <param name="HasMore">Whether further retained rows can be requested.</param>
public sealed record TableView(
    string Id,
    IReadOnlyList<TableColumn> Columns,
    IReadOnlyList<string[]> Rows,
    int TotalRowCount,
    bool HasMore = false) : ToolView
{
    /// <summary>
    /// Maximum number of display rows retained per table.
    /// </summary>
    public const int MaxRetainedRows = 10_000;

    /// <summary>
    /// Maximum number of rows sent with the initial panel.
    /// </summary>
    public const int FirstPageSize = 200;

    /// <summary>
    /// Gets the zero-based, row-major cell indices of database nulls in these rows.
    /// Omitted when there are none. Literal strings equal to "NULL" are not marked.
    /// </summary>
    public IReadOnlyList<int>? NullCells { get; init; }
}
