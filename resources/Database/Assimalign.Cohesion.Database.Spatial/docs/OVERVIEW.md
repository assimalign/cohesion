# Assimalign.Cohesion.Database.Spatial

`Planar` measures and compares two-dimensional geometries. It works entirely in
the input coordinate system. Distances and line lengths use its units and areas
use the square of those units. An SRID of 4326 on a geometry still gives
Cartesian results in degrees.

Use [Database.Types](../../Assimalign.Cohesion.Database.Types/docs/DESIGN.md)
to construct a shape or read WKT, EWKT, WKB, EWKB or a GeoJSON geometry.
Use `Planar.IsValid` for topological validation before applying predicates to
untrusted values. A point on a polygon edge intersects the polygon and has
distance zero from it. The point lies outside the polygon's interior.

```csharp
using Assimalign.Cohesion.Database.Spatial;
using Assimalign.Cohesion.Database.Types;

var parcel = DatabaseGeometry.Parse("POLYGON((0 0,4 0,4 4,0 4,0 0))");
var gate = DatabaseGeometry.Parse("POINT(0 2)");
bool touches = Planar.Intersects(parcel, gate); // true
bool inside = Planar.Within(gate, parcel);     // false
double area = Planar.Area(parcel);             // 16
```

## Geography

`DatabaseGeography` uses longitude then latitude in degrees. Construct it
directly from a checked geometry, or use its readers. Types accepts SRID
4326 and 0. Both operands need the same identifier. A model that clamps
coordinates must do so before construction. Spatial never clamps or reprojects.

Use `Sphere` for validity and relations. Every edge follows the shorter
great-circle arc, so equal latitudes can have a more poleward midpoint.
A ring describes its smaller side in either winding. Antipodal endpoints
leave the edge undefined. Equal hemispheres leave the interior undefined.
Check `Sphere.IsValid` for these conditions and for ring and hole topology.

`Sphere.Distance`, `Length`, `Area` and `WithinDistance` take a positive finite
radius. MongoDB 2dsphere uses `Sphere.MongoDbRadius` (6,378,100 m), Neo4j
point distance uses `Sphere.Neo4jRadius` (6,378,140 m), and the WGS84 mean
radius for PostGIS spherical calculations is `Sphere.PostGisRadius`
(about 6,371,009 m). A unit sphere gives radians and steradians.

`Wgs84` provides PostGIS-style geography measurements in metres and square
metres. For shapes it measures a spherical closest pair on the spheroid.
Relative to minimizing spheroid distance over those same great-circle
shapes, the choice of pair can cost up to 1.013%. The point inverse meets
a 15 nm bound on the published short WGS84 test set. Length sums geodesic
line segments. Area follows spheroid geodesics and subtracts holes.

```csharp
var crossing = DatabaseGeography.Parse("LINESTRING(179 0,-179 0)");
var gateAtDateLine = DatabaseGeography.Parse("POINT(180 0)");
bool onArc = Sphere.Within(gateAtDateLine, crossing); // true
double radians = Sphere.Length(crossing, 1);          // pi / 90
double metres = Wgs84.Length(crossing);               // about 222639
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
dependency. Model columns, reprojection and spatial indexing are outside its scope.
