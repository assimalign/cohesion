# Assimalign.Cohesion.Database.Types.Spatial

`PlanarGeometry` measures and compares two-dimensional geometries. It works
entirely in the input coordinate system. Distances and line lengths use its
units and areas use the square of those units. An SRID of 4326 on a geometry
still gives Cartesian results in degrees.

Use [Database.Types](../../Assimalign.Cohesion.Database.Types/docs/DESIGN.md)
to construct a shape or read WKT, EWKT, WKB, EWKB or a GeoJSON geometry.
Use `PlanarGeometry.IsValid` for topological validation before applying
predicates to untrusted values. A point on a polygon edge intersects the
polygon and has distance zero from it. The point lies outside the polygon's
interior.

```csharp
using Assimalign.Cohesion.Database.Types.Spatial;
using Assimalign.Cohesion.Database.Types;

var parcel = DatabaseGeometry.Parse("POLYGON((0 0,4 0,4 4,0 4,0 0))");
var gate = DatabaseGeometry.Parse("POINT(0 2)");
bool touches = PlanarGeometry.Intersects(parcel, gate); // true
bool inside = PlanarGeometry.Within(gate, parcel);      // false
double area = PlanarGeometry.Area(parcel);              // 16
```

## Geography

`DatabaseGeography` uses longitude then latitude in degrees. Construct it
directly from a checked geometry, or use its readers. Types accepts SRID
4326 and 0. Both operands need the same identifier. A model that clamps
coordinates must do so before construction. Spatial never clamps or reprojects.

Use `SphericalGeography` for validity and relations. Every edge follows the
shorter great-circle arc, so equal latitudes can have a more poleward midpoint.
A ring describes its smaller side in either winding. Antipodal endpoints
leave the edge undefined. Equal hemispheres leave the interior undefined.
Check `SphericalGeography.IsValid` for these conditions and for ring and hole
topology.

`SphericalGeography.Distance`, `Length`, `Area` and `WithinDistance` take a
positive finite radius. MongoDB 2dsphere uses `SphericalGeography.MongoDbRadius`
(6,378,100 m), Neo4j point distance uses `SphericalGeography.Neo4jRadius`
(6,378,140 m), and the WGS84 mean radius for PostGIS spherical calculations is
`SphericalGeography.PostGisRadius` (about 6,371,009 m). A unit sphere gives
radians and steradians.

`Wgs84Geography` provides PostGIS-style geography measurements in metres and
square metres. For shapes it measures a spherical closest pair on the spheroid.
Relative to minimizing spheroid distance over those same great-circle
shapes, the choice of pair can cost up to 1.013%. The point inverse meets
a 15 nm bound on the published short WGS84 test set. Length sums geodesic
line segments. Area follows spheroid geodesics and subtracts holes.

```csharp
var crossing = DatabaseGeography.Parse("LINESTRING(179 0,-179 0)");
var gateAtDateLine = DatabaseGeography.Parse("POINT(180 0)");
bool onArc = SphericalGeography.Within(gateAtDateLine, crossing); // true
double radians = SphericalGeography.Length(crossing, 1);          // pi / 90
double metres = Wgs84Geography.Length(crossing);                  // about 222639
```

`Intersects` includes boundary contact and the PostGIS 10 micrometre
spherical tolerance. `Disjoint` is its complement. `Covers` accepts full
boundary coverage. `Contains` and its converse `Within` also need an interior
point in common. `WithinDistance` uses the inclusive threshold in the selected
units. Empty operands give null distance and false predicates except disjoint.
Empty measures are zero.

`SpatialException.Code` distinguishes `MixedSrid`, `UnsupportedSrid`,
`InvalidDistance`, `InvalidRadius`, `InvalidPosition`, `AntipodalEdge` and
`AmbiguousHemisphere`. Geographic orientation uses exact integer determinants
of high-precision direction vectors. The [design](DESIGN.md) details precision,
limits, costs and reference examples. Shape operations accept cancellation
and leave the immutable inputs unchanged. The package has no model or hosting
dependency. Model columns and reprojection remain outside its scope.

## Cell keys for a B-tree

`SpatialCellIndex` describes a fixed extent and produces candidate keys. A
model owns the ordinary non-unique B-tree, the row references and the
snapshot. Spatial depends only on Types. No model currently exposes a spatial
index or a spatial column.

```csharp
var index = SpatialCellIndex.CreatePlanar(new(-100, -100), new(100, 100));
var stored = index.Cover(parcel);
foreach (var cell in stored)
{
    byte[] key = cell.EncodeKey(); // insert this key with the parcel's reference
}
var region = index.Ranges(index.Cover(gate));
var nearby = index.Ranges(index.Cover(gate, distance: 2));
```

A cell key is an eight-byte unsigned big-endian integer. For each interval
open a cursor from `IndexKey.FromUInt64(range.Start)` through
`IndexKey.FromUInt64(range.End)` **including both ends**. Hold one snapshot
across all seeks. Deduplicate references and run `PlanarGeometry.Intersects` or
`PlanarGeometry.WithinDistance` on the actual shapes. The Hilbert ranges cover
descendants and the precise keys of coarser ancestors, so either shape
can have the larger cells. The default budget is 16 cells per shape and
the maximum is 64. A planar box needs at least one cell and a globe needs
at least six. At most 31 intervals per covering cell survive before merging.

Use `CreateGeography(radius: SphericalGeography.PostGisRadius)` for spherical
distances in metres, or `CreateGeography()` for WGS84. Supply the same metric
to the exact check. `SphericalGeography.Intersects` works with both. Radial
projection onto six cube faces keeps local stretch ratios at most √3.
Great-circle arcs, the antimeridian and both poles share the same continuous
cube surface.
Subdivision keeps an enclosing cell whenever splitting would exceed the
budget. A buffer may extend past a planar extent, but the input shape itself
must fit.

`NearestAsync` takes the position, SRID, k, entry budget, a streaming range
scan and an exact distance callback. Return visible unsigned references from
the scan and use the corresponding `Distance` operation on the pinned value.
The search expands cell neighbourhoods until every unseen distance must
exceed the current k-th result. The returned `SpatialNearestResult` contains
an array of `SpatialNearestMatch` values and the number of candidates consumed.
Equal distances sort by ascending reference. A true `LimitReached` means
the result can be incomplete. Increase the budget
or use a full scan when a complete answer is required.

Persist the key format version, coordinate system, SRID, planar extent or
geography radius choice and covering limit. `InvalidExtent`, `OutsideExtent`,
`InvalidLevel`, `InvalidCoveringLimit` and `MixedSrid` identify definition
and query errors. See the [cell index design](DESIGN.md#cell-index) for the
projection, boundary convention, stop proof and storage contract.
