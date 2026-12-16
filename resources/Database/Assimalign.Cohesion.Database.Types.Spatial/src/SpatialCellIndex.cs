using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Types.Spatial.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial;

/// <summary>
/// An immutable definition for producing cell keys and candidate scans over a model-owned B-tree.
/// Confirm every candidate with the corresponding exact operation and use one snapshot throughout.
/// </summary>
public sealed class SpatialCellIndex
{
    /// <summary>
    /// The default number of cells available to cover one value.
    /// </summary>
    public const int DefaultCoveringLimit = 16;

    /// <summary>
    /// The maximum number of cells available to cover one value.
    /// </summary>
    public const int MaxCoveringLimit = 64;

    // Covers the spherical intersection tolerance and floating metric rounding.
    internal const double AngleGuard = 1e-11;

    private SpatialCellIndex(bool geography, DatabaseCoordinate min, DatabaseCoordinate max, int srid,
        int coveringLimit, double? radius)
    {
        if (coveringLimit < (geography ? 6 : 1) || coveringLimit > MaxCoveringLimit)
        {
            throw new SpatialException(SpatialErrorCode.InvalidCoveringLimit, ErrorMessages.InvalidCoveringLimit);
        }
        IsGeography = geography;
        Min = min;
        Max = max;
        Srid = srid;
        CoveringLimit = coveringLimit;
        Radius = radius;
    }

    /// <summary>
    /// Gets whether coordinates are geographic.
    /// </summary>
    public bool IsGeography { get; }

    /// <summary>
    /// Gets the inclusive minimum position of the extent.
    /// </summary>
    public DatabaseCoordinate Min { get; }

    /// <summary>
    /// Gets the inclusive maximum position of the extent.
    /// </summary>
    public DatabaseCoordinate Max { get; }

    /// <summary>
    /// Gets the required spatial reference identifier, including zero.
    /// </summary>
    public int Srid { get; }

    /// <summary>
    /// Gets the cell budget for one stored value or query.
    /// </summary>
    public int CoveringLimit { get; }

    /// <summary>
    /// Gets the spherical radius, or null for WGS84 geography or planar geometry.
    /// </summary>
    public double? Radius { get; }

    // Below the minimum WGS84 meridian radius a(1-f)^2.
    internal double DistanceScale => Radius ?? 6_300_000;

    /// <summary>
    /// Defines a planar index with a closed rectangular extent.
    /// </summary>
    /// <param name="min">The lower left corner.</param>
    /// <param name="max">The upper right corner.</param>
    /// <param name="srid">The nonnegative planar reference identifier.</param>
    /// <param name="coveringLimit">Between 1 and 64 cells.</param>
    /// <returns>The immutable index definition.</returns>
    /// <exception cref="SpatialException">Invalid extent, reference identifier or covering limit.</exception>
    public static SpatialCellIndex CreatePlanar(DatabaseCoordinate min, DatabaseCoordinate max,
        int srid = 0, int coveringLimit = DefaultCoveringLimit)
    {
        if (min.X >= max.X || min.Y >= max.Y)
        {
            throw new SpatialException(SpatialErrorCode.InvalidExtent, ErrorMessages.InvalidExtent);
        }
        if (srid < 0) { throw new SpatialException(SpatialErrorCode.UnsupportedSrid, ErrorMessages.PlanarSrid); }
        return new(false, min, max, srid, coveringLimit, null);
    }

    /// <summary>
    /// Defines a whole-sphere geography index.
    /// </summary>
    /// <param name="srid">The reference identifier, 4326 or zero.</param>
    /// <param name="radius">A positive finite sphere radius, or null for WGS84 distances in metres.</param>
    /// <param name="coveringLimit">Between 6 and 64 cells.</param>
    /// <returns>The immutable index definition.</returns>
    /// <exception cref="SpatialException">Invalid reference identifier, radius or covering limit.</exception>
    public static SpatialCellIndex CreateGeography(int srid = 4326, double? radius = null,
        int coveringLimit = DefaultCoveringLimit)
    {
        if (srid is not (4326 or 0)) { throw new SpatialException(SpatialErrorCode.UnsupportedSrid, ErrorMessages.UnsupportedSrid); }
        if (radius.HasValue) { GeographyInput.Radius(radius.Value); }
        return new(true, new(-180, -90), new(180, 90), srid, coveringLimit, radius);
    }

    /// <summary>
    /// Finds the owner of a position. Ties use the first face and then the higher grid ordinate.
    /// Each maximum edge belongs to the last cell on that axis.
    /// </summary>
    /// <param name="position">A position in this index's reference system.</param>
    /// <param name="level">The subdivision count from 0 through 30.</param>
    /// <returns>The unique cell at that level.</returns>
    /// <exception cref="SpatialException">The level or position is outside the index domain.</exception>
    public SpatialCell CellAt(DatabaseCoordinate position, int level = SpatialCell.MaxLevel)
    {
        if ((uint)level > SpatialCell.MaxLevel)
        {
            throw new SpatialException(SpatialErrorCode.InvalidLevel, ErrorMessages.InvalidLevel);
        }
        if (IsGeography)
        {
            GeographyInput.Position(position);
            return CubeVector.Project(Ray.From(position)).Cell(level).Encode();
        }
        int shift = SpatialCell.MaxLevel - level;
        int x = new PlanarAxis(Min.X, Max.X).Leaf(position.X) >> shift;
        int y = new PlanarAxis(Min.Y, Max.Y).Leaf(position.Y) >> shift;
        return new CellGrid(0, x, y, level).Encode();
    }

    /// <summary>
    /// Gets the four cyclic corners of a planar box or a great-circle quadrilateral.
    /// Planar limits round outwards. Geographic vertices are rounded longitude and latitude.
    /// </summary>
    /// <param name="cell">A cell from this definition.</param>
    /// <returns>Four positions, starting at the low corner in face coordinates.</returns>
    /// <exception cref="SpatialException">A planar index received a different face.</exception>
    public DatabaseCoordinate[] Bounds(SpatialCell cell)
    {
        CheckFace(cell);
        var (face, x, y, level) = CellGrid.Decode(cell);
        if (IsGeography)
        {
            return [Corner(x, y), Corner(x + 1, y), Corner(x + 1, y + 1), Corner(x, y + 1)];
        }
        var horizontal = new PlanarAxis(Min.X, Max.X);
        var vertical = new PlanarAxis(Min.Y, Max.Y);
        double left = horizontal.Boundary(x, level, false), right = horizontal.Boundary(x + 1, level, true);
        double bottom = vertical.Boundary(y, level, false), top = vertical.Boundary(y + 1, level, true);
        return [new(left, bottom), new(right, bottom), new(right, top), new(left, top)];

        DatabaseCoordinate Corner(int i, int j)
        {
            long size = 1L << level;
            var p = CubeVector.World(face, 2L * i - size, 2L * j - size, size);
            return new Ray(p.X, p.Y, p.Z).Coordinates();
        }
    }

    /// <summary>
    /// Finds every same-level cell touching an edge or a corner, including other faces.
    /// </summary>
    /// <param name="cell">A cell from this definition.</param>
    /// <returns>Up to eight distinct neighbours in key order.</returns>
    /// <exception cref="SpatialException">A planar index received a different face.</exception>
    public SpatialCell[] Neighbours(SpatialCell cell)
    {
        CheckFace(cell);
        var grid = CellGrid.Decode(cell);
        long size = 1L << grid.Level;
        long u = 2L * grid.X - size, v = 2L * grid.Y - size;
        var a = CubeVector.World(grid.Face, u, v, size);
        var b = CubeVector.World(grid.Face, u + 2, v + 2, size);
        var neighbours = new List<SpatialCell>(8);
        // Face changes are signed permutations. Two opposite corners therefore
        // determine the full contact interval on each incident face.
        for (int face = 0; face < (IsGeography ? 6 : 1); face++)
        {
            var first = a.Local(face);
            var last = b.Local(face);
            var high = CubeVector.High(first, last);
            if (high.Z != size) { continue; }
            var low = CubeVector.Low(first, last);
            for (int x = Start(low.X); x <= End(high.X); x++)
            {
                for (int y = Start(low.Y); y <= End(high.Y); y++)
                {
                    var other = new CellGrid(face, x, y, grid.Level);
                    if (other != grid) { neighbours.Add(other.Encode()); }
                }
            }
        }
        neighbours.Sort();
        return neighbours.ToArray();

        int Start(long value) => Math.Max(0, (int)((value + size) / 2) - 1);
        int End(long value) => Math.Min((int)size - 1, (int)((value + size) / 2));
    }

    /// <summary>
    /// Covers a planar shape, optionally buffered and intersected with the fixed extent.
    /// </summary>
    /// <param name="shape">A geometry in this index's reference system.</param>
    /// <param name="distance">A finite nonnegative buffer in coordinate units.</param>
    /// <param name="cancellationToken">Cancels traversal and subdivision.</param>
    /// <returns>Sorted cells for storage or a query, empty for an empty shape.</returns>
    /// <exception cref="ArgumentNullException">The shape is null.</exception>
    /// <exception cref="SpatialException">Wrong domain, mixed SRID, outside position or invalid distance.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public SpatialCell[] Cover(DatabaseGeometry shape, double distance = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(shape);
        if (IsGeography) { throw new SpatialException(SpatialErrorCode.InvalidExtent, ErrorMessages.InvalidExtent); }
        return CellCovering.Build(this, shape, distance, cancellationToken);
    }

    /// <summary>
    /// Covers a geography and its optional buffer, including the spherical intersection tolerance.
    /// </summary>
    /// <param name="shape">A valid geography in this index's reference system.</param>
    /// <param name="distance">A finite nonnegative buffer in radius units or WGS84 metres.</param>
    /// <param name="cancellationToken">Cancels traversal and subdivision.</param>
    /// <returns>Sorted cells for storage or a query, empty for an empty shape.</returns>
    /// <exception cref="ArgumentNullException">The shape is null.</exception>
    /// <exception cref="SpatialException">Wrong domain, mixed SRID or invalid distance.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public SpatialCell[] Cover(DatabaseGeography shape, double distance = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(shape);
        if (!IsGeography) { throw new SpatialException(SpatialErrorCode.InvalidExtent, ErrorMessages.InvalidExtent); }
        return CellCovering.Build(this, shape.Geometry, distance, cancellationToken);
    }

    /// <summary>
    /// Produces inclusive descendant and ancestor key ranges for a candidate scan.
    /// </summary>
    /// <param name="covering">The cells of one query from this definition.</param>
    /// <returns>Sorted merged intervals. Deduplicate references and check the exact predicate.</returns>
    /// <exception cref="SpatialException">Too many cells or a different face on a planar index.</exception>
    public SpatialKeyRange[] Ranges(ReadOnlySpan<SpatialCell> covering)
    {
        if (covering.Length > CoveringLimit)
        {
            throw new SpatialException(SpatialErrorCode.InvalidCoveringLimit, ErrorMessages.InvalidCoveringLimit);
        }
        foreach (var cell in covering) { CheckFace(cell); }
        return CellRanges.Merge(covering);
    }

    /// <summary>
    /// Expands rings of cells until no remaining entry can improve the exact top k or the budget stops the scan.
    /// </summary>
    /// <param name="position">The query position.</param>
    /// <param name="srid">The query reference identifier.</param>
    /// <param name="k">Maximum number of distinct results. Zero skips the scan.</param>
    /// <param name="candidateLimit">Maximum number of visible entries to consume, including repeated references.</param>
    /// <param name="scan">Streams visible references for one inclusive key range on the caller's pinned snapshot.</param>
    /// <param name="distance">Computes the reference's exact nonnegative distance using this index's metric on that snapshot.</param>
    /// <param name="cancellationToken">Cancels enumeration, distance evaluation and ring expansion.</param>
    /// <returns>Distinct matches ordered by distance then unsigned reference, consumed entry count and a flag
    /// indicating a potentially incomplete result due to the limit.</returns>
    /// <exception cref="ArgumentNullException">A callback is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The count or candidate limit is negative.</exception>
    /// <exception cref="SpatialException">Mixed SRID, invalid position, or a negative or NaN candidate distance.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public ValueTask<((ulong EntryReference, double Distance)[] Matches, int Candidates, bool LimitReached)> NearestAsync(
        DatabaseCoordinate position, int srid, int k, int candidateLimit,
        Func<SpatialKeyRange, CancellationToken, IAsyncEnumerable<ulong>> scan,
        Func<ulong, CancellationToken, ValueTask<double>> distance, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(distance);
        ArgumentOutOfRangeException.ThrowIfNegative(k);
        ArgumentOutOfRangeException.ThrowIfNegative(candidateLimit);
        cancellationToken.ThrowIfCancellationRequested();
        if (srid != Srid) { throw new SpatialException(SpatialErrorCode.MixedSrid, ErrorMessages.MixedSrid); }
        return CellSearch.FindAsync(this, position, CellAt(position, CellSearch.InitialLevel), k, candidateLimit, scan, distance, cancellationToken);
    }

    private void CheckFace(SpatialCell cell)
    {
        if (!IsGeography && cell.Face != 0)
        {
            throw new SpatialException(SpatialErrorCode.InvalidExtent, ErrorMessages.InvalidExtent);
        }
    }
}
