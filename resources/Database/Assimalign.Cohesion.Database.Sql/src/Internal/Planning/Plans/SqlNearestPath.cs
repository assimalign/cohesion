using System.Diagnostics;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The nearest search of one execution. The reusable bound plan has no origin and no posting handle.
/// </summary>
/// <param name="Index">The spatial index.</param>
/// <param name="Posting">Its postings at the statement's snapshot.</param>
/// <param name="Grid">The cells of the index.</param>
/// <param name="Origin">The position the distances start at.</param>
/// <param name="Count">LIMIT plus OFFSET.</param>
/// <param name="Rows">The number of rows the exact sort reads.</param>
/// <param name="ReadCost">The cost of reading one of them, in rows of a scan.</param>
/// <param name="KeepsTies">Whether the sort reads rows at equal distances in the order of the search.</param>
internal sealed record SqlNearestPath(SqlCatalogIndex Index, PostingIndex Posting, SpatialCellIndex Grid,
    DatabaseCoordinate Origin, int Count, long Rows, int ReadCost, bool KeepsTies)
{
    /// <summary>
    /// Gets the work after which the search gives up when WHERE admits every row, a quarter of the sort's.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal long WorkLimit => Rows * (ReadCost + SortCost) / 4;

    /// <summary>
    /// The cost of measuring and comparing a row, in rows of a scan.
    /// </summary>
    internal const int SortCost = 2;
}
