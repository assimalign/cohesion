using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Returns a page of display rows from a retained table.
/// </summary>
/// <param name="Rows">Rows in result order.</param>
/// <param name="TotalRowCount">Count before retention and paging.</param>
/// <param name="HasMore">Whether the host holds more rows after this page.</param>
public sealed record RowPage(IReadOnlyList<string[]> Rows, int TotalRowCount, bool HasMore);
