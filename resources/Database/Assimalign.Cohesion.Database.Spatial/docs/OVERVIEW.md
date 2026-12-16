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

The [design](DESIGN.md) explains boundary and empty-set behavior, complexity
and exact arithmetic. All operations are synchronous, accept cancellation and
leave the immutable inputs unchanged. The package has no model or hosting
dependency. Model columns, geodetic operations, reprojection and spatial
indexing are outside its scope.
