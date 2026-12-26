# Database.Types.Spatial design

## Family and ownership

The Database area root references both independent children. Spatial calls
Types for immutable coordinates and geometry structure.

```mermaid
flowchart LR
    Root["Assimalign.Cohesion.Database"] --> Spatial["Database.Types.Spatial"]
    Graph["Database.Graph"] --> Spatial
    Root --> Types["Database.Types"]
    Spatial --> Types
```

| Assembly | Responsibility |
|---|---|
| `Assimalign.Cohesion.Database.Types` | Values, structural validation, SRIDs, interchange formats and tuple components |
| `Assimalign.Cohesion.Database.Types.Spatial` | Planar and geographic validity, measurements, relations, cell keys and its own coded exception |
| `Assimalign.Cohesion.Database` | Aggregates both children and supplies the model-independent engine contracts |

The measurement and predicate operations are stateless. The input tree is immutable, has at most
32 levels including rings and carries one SRID throughout. An operation owns
its integer coordinate buffers and releases all references on return.
`DatabaseGeography` has no planar overload. Passing a geometry explicitly
selects Cartesian semantics, regardless of its SRID. There is no reprojection.

## Planar topology

The rules follow [OGC Simple Feature Access, part 1, sections 6 and 9](https://docs.ogc.org/is/06-103r4/06-103r4.pdf)
and the [PostGIS definition of within](https://postgis.net/docs/ST_Within.html).
Call `IsValid` before evaluating predicates on input of unknown validity.
Predicates assume valid inputs and do not pay for a separate validity pass.

- Points have empty boundaries. A point is within itself. A line has its two
  ends as boundary unless closed. The endpoint count across line components
  uses the mod-two rule. A shared endpoint occurring twice is interior.
- The exterior ring and every hole ring are polygon boundary. A hole's open
  interior is exterior to the polygon. Ring winding does not affect membership.
  Collections use the union of components. Empty components contribute nothing.
  At a point covered by several dimensions the polygon location takes precedence,
  then line location, then isolated point membership. At shared polygon edges
  and vertices an angular sweep tests all incident sectors. A seam surrounded
  by polygon interiors is interior to the collection.
- `Intersects` needs one shared point anywhere, including an endpoint, tangent
  or coincident edge. `Disjoint` is its complement.
- `Within(a, b)` requires every point of `a` to lie in `b` and at least one
  common interior point. Boundary contact alone fails. A line whose endpoints
  lie on a polygon boundary and whose open segment runs inside passes.
  `Contains(a, b)` is `Within(b, a)`.
- `Distance` gives the minimum Euclidean separation. `WithinDistance` compares
  the exact squared separation to the squared inclusive threshold. A zero
  threshold is equivalent to intersection, even if a positive mathematical
  distance rounds to zero in binary64.
- An empty operand produces null distance and false for all predicates except
  disjoint. Empty geometries are valid, have null envelope, zero area and zero
  length. The envelope of a point has equal minimum and maximum corners.
- `PointCentroid` counts duplicate points and skips empty members, using exact
  coordinate sums before division. It returns null for empty inputs and kinds
  other than Point and MultiPoint.
- `Area` sums absolute exterior areas less absolute hole areas.
  [Length](https://postgis.net/docs/ST_Length.html) counts line components only.
  Overlapping collection members contribute independently to these sums.

A line needs at least two different positions. Line self-crossing is permitted.
A ring must close and retain at least three edges after consecutive duplicates
are removed. Nonadjacent edge contacts and adjacent reversals violate simplicity.
The validator checks the intervals between ring contacts for crossing, exterior
holes and nested holes. Tangencies are legal if the polygon interior remains
connected. The validator joins rings at distinct contact points and detects
cycles with a disjoint-set forest. Several rings touching at one place form one
junction. Multipolygon members may meet at isolated points. Shared edge
intervals and overlapping interiors fail. A geometry collection validates each
member independently. `SpatialValidity` describes the first failed condition,
including short or open paths built for diagnosis with `DatabaseGeometry.Create`.

## Planar decisions and numerical results

A finite double is a signed integer significand times a power of two.
`ExactGrid` takes the smallest occupied binary place across both inputs and,
when present, the distance threshold. It scales every coordinate to an integer
in that unit. Removing only trailing zero bits makes the conversion lossless,
including for subnormals. `BigInteger` differences, determinants and dot
products cannot overflow. Segment intersection uses closed coordinate bounds
and the signs of the two pairs of orientations. A half-open horizontal ray
classifies ring membership without dividing or selecting a tolerance.

The distance search checks for containment and segment contacts. Otherwise the
minimum is a point pair or a point projected onto a segment, clamped to its
ends. A perpendicular squared distance is the squared determinant divided by
the squared segment length. Rational comparisons use cross multiplication.
For area the signed cross products accumulate exactly before conversion.
Metric results round to double precision. The conversion scales large integers
before division or square root to avoid intermediate overflow. A result beyond
the double range can become infinity. Line length sums binary64 hypotenuses.

For line coverage, split every input edge at target line and ring crossings
and overlap ends. Classify one rational point of each open interval. Isolated
points cannot cover an interval. Closed-set continuity covers the cut points.
For area coverage, split the edges of **both** polygon sets. Both sides of
every resulting interval are tested by adding an infinitesimal normal to a
rational interior point. A zero linear expression takes the sign of its
directional derivative. This examines every bounded face, including a target
hole entirely surrounded by the input. No numeric offset or rounding is used.

## Planar cost, limits and failures

Let `n` and `m` count positions and parts of the operands, and `s = n + m`.
The bounds count arithmetic operations. Fixed binary64 exponent limits bound
the size of an ordinate. Exact intermediates have larger constant costs.
Working storage below excludes input and the bounded traversal stack.

| Operation | Worst-case time | Extra space |
|---|---|---|
| Envelope, length, area, point centroid | O(n) | O(1) |
| Validity | O(n³) including interval classification across rings, O(n²) for one simple ring | O(n²) contact and cut bound |
| Distance, intersects, disjoint, within distance | O(nm + n + m) | O(s) |
| Within, contains | O(s³) for individual shapes, O(s³ log s) with coincident collection edges | O(s) |

An isolated point or line endpoint may need a sweep of all incident sectors.
There are O(s) such queries and each can cost O(s²). The O(s²) open-interval
samples have already been split at all vertices. Their incident edges lie on
one line, so only two sectors need classification. Sorting coincident rays
at these samples accounts for the extra logarithmic factor.

The algorithms poll the supplied token during traversal, edge comparisons,
classification and interval processing. Cancellation throws
`OperationCanceledException`. Null input fails with `ArgumentNullException`.
`SpatialException.Code` is `MixedSrid` for unequal identifiers, including
zero versus a specified identifier, even on empties. `InvalidDistance`
rejects a negative, infinite or NaN threshold. Topological invalidity uses
`IsValid` and a reason instead of an exception.

## Independent planar checks

`SHAPES.tsv` pairs canonical text and hexadecimal WKB with validity classes
and measurements. `PAIRS.tsv` uses zero-based shape rows and records distances,
thresholds and predicates. A dash means no minimum or an inapplicable
measurement. These fixtures use integer coordinates and independently encoded
binary layouts. The tests also generate 20,000 deterministic grid pairs.

The brute-force test oracle walks every quarter-unit position of horizontal,
vertical and 45-degree segments. With integer endpoints the line arrangement
has integer and half-integer vertices. The open edges and triangular regions
of each unit square contain quarter-grid representatives. Nearest projections
land on the half-grid. The oracle fills the convex fixture rings by scanline,
counts lattice points for area and compares every candidate pair using integer
squared distances. The restricted directions are a property of this oracle.
The implementation supports arbitrary finite double coordinates.

Additional cases use [OGC table 6](https://docs.ogc.org/is/06-103r4/06-103r4.pdf),
the [PostGIS area](https://postgis.net/docs/ST_Area.html),
[intersection](https://postgis.net/docs/ST_Intersects.html),
[distance threshold](https://postgis.net/docs/ST_DWithin.html),
[distance](https://postgis.net/docs/ST_Distance.html) and
[validity](https://postgis.net/docs/ST_IsValid.html) examples and the
[orientation grids in figure 2](https://people.mpi-inf.mpg.de/~mehlhorn/ftp/classroomExamplesNonrobustness.pdf).
The NativeAOT sample exercises the codecs, predicates, measurements and mixed
reference refusal without runtime code generation.

## Geography and reference systems

`DatabaseGeography` supplies an immutable tree of longitude, latitude pairs
in degrees. [Types](../../Assimalign.Cohesion.Database.Types/docs/DESIGN.md#spatial-values-and-interchange)
already enforces finite coordinates, longitude in [−180,180], latitude in
[−90,90], and SRID 4326 or 0. Documents can rely on that refusal. Graph
wraps longitude and validates latitude in GraphPoint. It passes the horizontal
coordinate of either geographic SRID to the same spherical operations. Spatial applies
the same extent checks to bare geographic positions. It
performs no reprojection.

| Consumer semantics | Measurement | Source |
|---|---|---|
| Documents | `SphericalGeography.MongoDbRadius` = 6,378,100 m | MongoDB [geospatial constants](https://github.com/mongodb/mongo/blob/master/src/mongo/db/geo/geoconstants.h) and [spherical conversions](https://www.mongodb.com/docs/manual/core/indexes/index-types/geospatial/2d/calculate-distances/) |
| Graph | `SphericalGeography.Neo4jRadius` = 6,378,140 m | Neo4j [geographic CRS calculator](https://github.com/neo4j/neo4j/blob/5.26.0/community/values/src/main/java/org/neo4j/values/storable/CRSCalculator.java#L122) and [point.distance](https://neo4j.com/docs/cypher-manual/current/functions/spatial/) |
| SQL geography | `Wgs84Geography` uses equatorial radius a = 6,378,137 m, flattening f = 1/298.257223563, polar radius b = a(1−f) | PostGIS [distance](https://postgis.net/docs/ST_Distance.html), [length](https://postgis.net/docs/ST_Length.html) and [area](https://postgis.net/docs/ST_Area.html) |
| SQL spherical option and intersection tolerance | `SphericalGeography.PostGisRadius` = (2a + b)/3 ≈ 6,371,008.771415 m | PostGIS [spheroid initialization](https://github.com/postgis/postgis/blob/master/liblwgeom/lwspheroid.c#L42) |

The caller supplies the radius on every spherical measurement. Radius one
gives central angles in radians and areas in steradians. The constants
above give metres and square metres. Both models sum line strings only
for length, exclude polygon perimeters, subtract hole areas from shell
areas and count collection components independently. Summation retains
a correction for low bits lost to rounding.

### Edges, boundaries and validity

Topology follows the [great-circle segments](https://postgis.net/docs/ST_Segmentize.html)
of PostGIS geography. The arc from 179° to −179° on the equator spans 2°.
An edge between (−45°,60°) and (45°,60°) reaches about 67.79° north at
longitude zero. An arc can pass through a pole. At a pole all longitudes
denote one position, and the two signs of 180° always agree. Two antipodal
points have a distance, but cannot define a unique edge.

* [Intersects](https://postgis.net/docs/ST_Intersects.html) accepts a common
  point, including tangencies and shared boundaries, and a spherical gap of
  at most 0.00001 m on the PostGIS sphere. `Disjoint` is its complement.
  `WithinDistance` compares the selected model's computed distance to the
  supplied inclusive threshold. It adds no intersection tolerance.
* [Covers](https://postgis.net/docs/ST_Covers.html) requires every point of
  the second operand to be in the first, boundary included. Reversing the
  arguments gives covered-by. The [within](https://postgis.net/docs/ST_Within.html)
  and [contains](https://postgis.net/docs/ST_Contains.html) reference pages
  specify geometry signatures. Spatial extends those interior rules to
  geographic arcs. `Within(a, b)` requires `Covers(b, a)` and a common
  interior point. `Contains(a, b)` is `Within(b, a)`. A boundary point alone
  fails the strict test. A line with ends on the boundary and open arc
  inside passes. These tests use no distance tolerance.
* Points have no boundary. Line ends have mod-two parity across components,
  so the ends of a closed line cancel. Shell and hole edges belong to the
  boundary. Open holes are exterior. Collections take the union, with area
  membership taking precedence over lines and then points. Where polygons
  abut, all incident sectors must be covered for a boundary point to become
  interior. Empty operands give null distance and false predicates except
  disjoint. Empty shapes are valid with zero area and length.
* The supported convention is the **smaller side** of each simple ring,
  independent of winding. Reversing a ring cannot encode the larger
  complement. A ring dividing the sphere exactly in half has no preferred
  side and is refused. Spherical signed area chooses the side. Like the
  measured area, this choice is subject to binary64 rounding at 2π.
* `SphericalGeography.IsValid` applies the planar simplicity, connected interior,
  hole placement and multipolygon contact rules above to spherical arcs.
  It counts positions after identifying geographic aliases and removing
  consecutive duplicates. A nonempty line needs two distinct positions and
  may cross itself. A ring needs closure, three remaining edges and nonzero
  area. It cannot retrace or touch itself. Holes can touch at isolated
  points if the interior stays connected. Multipolygons may touch at points,
  with no area or edge overlap. Collections validate members independently.
  Call this check on untrusted values. Measurements and predicates assume
  valid topology and check edge and hemisphere ambiguity themselves.

### Exact arc decisions

`Ray` stores a positive multiple of a unit direction as three integers.
Reduce longitude and latitude to octants in degrees. Evaluate sine and
cosine with a fixed-point Taylor expansion through degree 41, with 128
fractional bits and extra places for small arguments. Keep the horizontal
products unrounded. The axes, meridians, opposite longitudes and poles then
agree by construction. The conversion approximates trigonometric functions.
All subsequent determinant **signs on these input directions** are exact.
This guarantee does not extend to exact transcendental functions on arbitrary
real angles.

For endpoints A and B, the sign of (A × B) · P chooses the side. Inward
tangent planes bound the minor arc on its great circle. Two straddles
alone are insufficient because each great circle has two intersections
with the other. The signs at the two starts must select the same one.
A zero sign invokes the closed-arc test. In the nearly coplanar regression,
A and B have longitudes −h and h, both at latitude f, and P has longitude
zero at f. Their determinant is 2 cos²(f) sin(f) sin(h) (cos(h) − 1).
It is strictly negative for the small positive angles tested. A direct
binary64 computation gives zero or the opposite sign.

For ring membership, start at the interior of an edge whose plane misses
the query. The signed area determines the inside side at the start.
Count crossings of the minor arc to the query, using a half-open vertex
rule. This works even when the opposite pole or the query's antipode is
inside. Coverage splits arcs at intersections and overlap endpoints. Sums
of successive intersection rays sample open intervals exactly. To test
faces on either side, evaluate each linear sign at the sample and, on
zero, at an infinitesimal displacement along the arc normal. This includes
the inward endpoint tests. Testing both boundary sets finds hidden holes.
A tangent-plane angular sweep handles seams shared by several polygons.

### Spherical measurements

Distance uses atan2 of the cross-product magnitude and dot product, with
common powers of two removed before conversion to binary64. This retains
small angles and resolves angles close to π. The closest point on an arc
is the normalized projection into its plane if that projection lies on
the arc, otherwise a nearer endpoint. For disjoint arcs a minimum occurs
at an endpoint of at least one arc. Interior stationary pairs on distinct
great circles away from their crossings cannot be strict minima. The
search checks polygon containment, all arc contacts and all point and
endpoint candidates.

A ring within the open hemisphere centered on its first vertex is a sum
of signed triangle solid angles. The exact determinant numerator preserves
small areas. For wider rings, total exterior turning gives the area
modulo 4π, avoiding a fan diagonal with antipodal ends. The signed result
selects the smaller side. Metrics are rounded to binary64. The grid
comparison allows 10⁻¹³ radians of absolute distance error.

### WGS84 inverse and area

The implementation integrates the auxiliary-sphere equations (7) and (8)
of [Algorithms for geodesics](https://arxiv.org/abs/1109.4448) directly.
It uses no geodesic package. Write β for reduced latitude with
tan β = (1−f) tan φ, σ for auxiliary arc, ω for auxiliary longitude,
e² = f(2−f), and k for the conserved east component cos β sin α.
Along a trial path z = sin β varies sinusoidally with σ. Put
D = √(1−e²(1−z²)). Then

* distance divided by a is σ minus the integral of e²(1−z²)/(1+D),
* geographic longitude difference is ω minus k times the integral of
  e²/(1+D).

Both integrals run from 0 to σ. Sixteen-point quadrature evaluates the
smooth corrections. The longitude correction is bounded by πf. The
solver keeps a root bracket and tries fixed-point steps inside it, then
bisects. Near π it solves for the supplement to retain precision. At
opposite latitudes a family of auxiliary semicircles can reach the same
endpoint. If the required correction lies in that range, the solver
instead bisects k at σ = π. It selects the northward member for a tie.
Exact antipodes have half the meridian circumference. The iteration
limits are 64 for the semicircle branch and 1,152 for longitude, allowing
for the full binary64 exponent range.

The inverse acceptance bound is 15 nm absolute on the published short
WGS84 set. Against its decimal distances the maximum is 5.31 nm or less,
with median 0.74 nm and mean 0.98 nm. This is empirical accuracy over
the reference positions, including 1,000 near-antipodal rows. Length
sums those individual inverse distances, so the per-edge error and final
rounding accumulate.

For shape distance, follow the PostGIS [geography distance search](https://github.com/postgis/postgis/blob/master/liblwgeom/lwgeodetic_tree.c#L616-L631).
Find a closest pair on the **sphere**, then measure that pair on WGS84.
At a separation below 10⁻⁹ radians (about 6 mm), converting a projected
witness back into degrees can erase the gap. In this case evaluate the
WGS84 metric on the exact great-circle tangent, averaging the two end
scales. The local scale varies smoothly even at the poles. Its fractional
change along a unit arc is bounded by 0.03 per radian from the curvature
formulas, giving less than 0.001 nm of local approximation error here.
For two input points the inverse always uses the original ordinates.
Ties may select different witnesses. This approximates minimizing WGS84
point distance over the same great-circle sets. In geodetic latitude and
longitude, the ellipsoid's local length per unit spherical length is
between a(1−f)² and a/(1−f), the extreme curvature radii. The bounds
carry through path integration and minimization. Thus for spherical
minimum angle θ the true minimum and the returned witness distance both
lie between these multiples of θ. In exact arithmetic the witness
overestimates the minimum by at most (1−f)⁻³ − 1, under **1.013%**.
This bound excludes floating rounding and makes no claim for a different
set traced by ellipsoid geodesics. Intersecting sets give zero.

For area, each edge follows the shortest **spheroid geodesic**. Integrate
the surface strip to the equator. In units of a² its primitive per radian
of longitude is Q = (zD + (1−e²) atanh(ez/D)/e)/2. Split off Q(1) times
the auxiliary spherical excess. The remaining integrand is
k (QD − Q(1)z)/(1−z²). Expanding the difference of the atanh series
through eight powers of e² removes the apparent pole singularity. An odd
longitude winding needs a half-surface correction. Reduce modulo the full
surface and take the smaller absolute area. The tests check five published
strips to 0.5 m² and rounded polar areas to 1 m². These are example
tolerances. There is no uniform relative area guarantee for nearly
cancelling strips, tiny polar caps or nearly equal shells and holes.

### Geographic costs, limits and failures

Let n and m count input positions and parts, and s = n + m. The bounds
count arithmetic operations. Coordinate exponents, integration order and
inverse iteration limits are fixed. Exact integer intermediates have
larger constant costs. These operations work directly on the shapes.

| Operation | Worst-case time | Working space |
|---|---|---|
| Two-position distance, either model | O(1) | O(1) |
| Length and area, either model | O(n) | O(n) |
| Shape distance and within distance, intersects and disjoint | O(nm + s) | O(s) |
| Within, contains and covers | O(s³ log s) including coincident collection edges | O(s) |
| Validity | O(n²) for a single ring, O(n³) across rings and multipolygons | O(n) |

Each coverage edge has O(s) cuts. Face samples cost O(s) per interval.
Seams at interval samples have collinear incident tangents with at most
two distinct sectors. A vertex query can cost O(s²) to classify all
sectors, and there are O(s) such queries. Validity processes one ring's
contacts at a time. The shared limits are 65,536 positions, 4,096 parts
and 32 levels including rings. Only traversal of that bounded tree uses
recursion. Shape operations poll cancellation during traversal, arc and
interval loops and classification. Cancellation throws
`OperationCanceledException`. Null operands throw `ArgumentNullException`.

| `SpatialException.Code` | Reason |
|---|---|
| `MixedSrid` | Different operand identifiers, including zero versus 4326, even for empties |
| `UnsupportedSrid` | Defensive WGS84 guard for any identifier other than 4326 or 0. Public construction already refuses it in Types with CK02014 |
| `InvalidDistance` | Negative or nonfinite threshold |
| `InvalidRadius` | Nonpositive or nonfinite radius |
| `InvalidPosition` | A bare coordinate exceeds the geographic extents |
| `AntipodalEdge` | Opposite endpoints on one edge |
| `AmbiguousHemisphere` | A ring divides the sphere in half |

`IsValid` reports the last two conditions through matching `SpatialValidity`
members. Other failures of topology use the existing validity reasons.

### Independent geography checks

[GEODESICS.tsv](../tests/TestObjects/GEODESICS.md) retains all 10,000
inverse problems from the published short set. The tests compare the
forward result to decimal metres and check reverse distances too.
The sphere oracle uses decimal rotations on an integer-degree grid,
chord half angles, a two-variable least-squares projection, both circle
intersection points and convex half-space membership. It enumerates
all vertex and arc pairs. For the generated convex sets, covering all
vertices proves coverage and the normalized vertex mean witnesses
interior contact. This restriction belongs to the oracle. Separate tests
cover nonconvex unions, holes, parity and full interval coverage.

The deterministic 20,000 pairs cluster around the equator, antimeridian
and both poles. Examples also reproduce PostGIS distances and lengths,
the MongoDB [proximity example](https://www.mongodb.com/docs/manual/reference/operator/aggregation/geonear/)
and the Neo4j [station-to-office example](https://neo4j.com/docs/cypher-manual/current/functions/spatial/).
The NativeAOT sample checks both measurement models.

## Cell index

[Graph point indexes](../../Assimalign.Cohesion.Database.Graph/docs/DESIGN.md#point-indexes)
store one `CellAt` leaf per element version. Graph clamps Cartesian coordinates
to the catalog extent and prefixes keys by the original SRID. Its spherical
covers use a unit radius and angular distances. Only descendants can contain
a stored leaf, so Graph scans `LeafRange` for each disjoint cover cell.

`SpatialCellIndex` is a reusable, immutable definition. A model inserts one
entry for each cell returned by `Cover`, with the row version's unsigned
reference as the B-tree tiebreaker. Delete the same keys for that version.
Empty shapes have no keys. The tree must allow duplicate keys. Keep a single
read snapshot pinned through all seeks, row fetches and exact comparisons.
Spatial owns no pages and its only Database dependency is Types.

Persist key format **1**, planar or geographic domain, SRID, the four planar
extent ordinates as binary64 when planar, the geographic metric (WGS84 or
a positive finite sphere radius in the caller's units) when geographic, and
the cell budget. Keep these values fixed. Changing them requires rebuilding
the keys. The version fixes the projection, curve orientation, depth, boundary
convention, conservative rounding and subdivision policy. The search budget
and k belong to the query.

### Grid, projection and ownership

A planar extent is a closed, finite rectangle with positive width and height.
Map each axis independently to [0,1]. At level L the grid has 2^L cells per
axis, from one root to 2^30 per axis. Take the floor of the scaled position,
except that the maximum belongs to the last cell. An internal boundary
belongs to the higher coordinate. Use exact dyadic differences and integer
division, even for a subnormal gap or a width that would overflow binary64.
A coarser cell takes the high bits of the leaf indices. `Bounds` rounds
planar corners outwards when the exact dyadic limits are unrepresentable.

Geography uses six square faces of a cube. Divide the direction vector
by its largest absolute component. The following face frames list world
directions in local (u,v) coordinates on [−1,1]². At a tie use the first
face in table order, then the same floor and maximum rules as on the plane.

| Face | Outward axis | World direction |
|---|---|---|
| 0 | +X | (1, u, v) |
| 1 | +Y | (−v, 1, u) |
| 2 | +Z | (−u, −v, 1) |
| 3 | −X | (−1, −u, −v) |
| 4 | −Y | (v, −1, −u) |
| 5 | −Z | (u, v, −1) |

Use the same integer `Ray` as the geographic predicates. Scale cube
coordinates by S = 2^44. Preserve exact even integers and represent the
open interval between successive even integers by its odd midpoint. This
uses integer quotient and remainder. All subdivision boundaries are even
in these units, so the replacement preserves each side decision and each
tie. No platform trigonometric function participates in key assignment.
The rounded longitude and latitude corners from `Bounds` are for display.
The exact boundary is the minor great-circle arc between corner rays.

The cube keeps distortion bounded. On a face let r² = 1 + u² + v².
Differentiating (1,u,v)/r gives a metric matrix I/r² − (u,v)(u,v)ᵀ/r⁴.
The two length scales are 1/r and 1/r², between 1/3 and 1, with ratio
at most √3. In the reverse direction each cube coordinate is a quotient
by the dominant component w of a unit vector. For instance the gradient
of u has norm √(1+u²)/|w| ≤ √6. The projection is continuous across edges,
so integrating along a unit-speed great circle bounds the change in each
world cube coordinate by √6 times the angular distance, including paths
through corners. The implementation rounds this factor up to 2.5.

Both longitude aliases at the antimeridian give one ray. The poles are
face centres. To find neighbours, rotate a cell's two opposite corners
into each face frame using integer sign changes and permutations. Where
the cell touches that face, enumerate exactly the closed grid intervals
meeting the contact rectangle, edge or vertex. Exclude the cell itself.
This construction is symmetric, including the three faces incident on a
cube vertex, and gives at most eight neighbours.

### Hilbert order and keys

On each face the first Hilbert digit visits quadrants 00, 01, 11, 10.
Exchange axes on entry to the first and last quadrants, also reflecting
both axes for the last. Repeating this rule gives an edge-continuous
traversal. The frames above align the exit corner of each face with the
entry of the next. A planar tree uses only face zero.

For a level L curve prefix h of 2L bits, form the following 64-bit word
from most to least significant bits.

| Field | Bits |
|---|---:|
| Face | 3 |
| Hilbert prefix h | 2L |
| One marker bit | 1 |
| Zero suffix | 2(30−L) |

The least significant one gives the level. For key c with marker value b
the first and last leaf keys are c−(b−1) and c+(b−1). All descendants,
including intermediate levels, sort in this closed interval. Disjoint
subtrees have disjoint intervals. Serialize c as eight unsigned big-endian
bytes, exactly `IndexKey.FromUInt64(c)`. Unsigned lexicographic comparison
examines the most significant differing byte first. It agrees with
`SpatialCell.CompareTo` even for faces with the high bit set. Use the raw
encoding consistently for keys and both inclusive range endpoints. A
`DatabaseKeyWriter.AppendInt64` component carries a type tag and flips the
sign bit. It uses a different encoding.

### Conservative covers and scans

Validate topology separately, as for the exact operations. Build a
rectangle per point, line or polygon on the plane. Use the whole envelope,
including holes, expand each axis by the query distance and clip the
buffer to the extent. Check the original ordinates before clipping. The
enlarged rectangle contains the Euclidean buffer. Process members of a
collection independently so that distant components can refine separately.

For geography use cube bounds for each point, line or polygon shell.

1. Enclose the projected vertices in a three-axis box, expanding each end
   by one fixed-point unit for the midpoint representation. Let f be the
   largest of the three lower bounds and the negatives of the three upper
   bounds. If f ≤ 0, keep the whole sphere for that component.
2. Otherwise all vertices lie strictly in one open coordinate hemisphere.
   A minor arc is a positive combination of its endpoints. Central
   projection to the hemisphere's tangent plane gives straight edges, so
   the bounded polygon interior lies in their convex hull. It is the
   smaller spherical side because it lies in an open hemisphere. Ignoring
   holes can only add candidates. Thus each required direction is the
   radial projection of some convex combination of the cube vertices.
3. Such a combination stays in the box and its maximum absolute component
   is between f and S. Rescaling to the cube expands each positive upper
   bound by at most S/f and likewise the magnitude of each negative lower
   bound. Round outwards and cap at the face planes. Expand for the buffer
   and intersect the box with every face it reaches. Convert the resulting
   rectangles to inclusive leaf coordinate intervals.

For a sphere divide the distance by the chosen radius. For WGS84 divide
by 6,300,000 m, below the minimum curvature radius a(1−f)². The metric
bound above applies to the spherical closest pair measured on WGS84 as
well. Increment the distance by one binary64 step before division to
cover rounding, even for subnormal radii. Add 10⁻¹¹ radians for metric
rounding and the `SphericalGeography.Intersects` tolerance (about
1.57 × 10⁻¹² radians). This guard also applies on insertion. Multiply by
2.5 and round up to cube units. A displacement of two cube units before
scaling spans a whole axis. These conservative choices can produce multiple
cells even for points very near a boundary.

Start with the intersecting face roots. In breadth-first order replace
a partially covered cell by all its overlapping children only if the
terminal and queued cells still fit the budget N. A single-child descent
is free. Keep a fully covered cell, a leaf or a cell that cannot split.
Every replacement preserves coverage. No step enumerates the leaf grid.
N defaults to 16, with a maximum of 64 and minima of 1 planar or 6
geographic. For m input positions and parts and L = 30 the worst case is
O(mNL + N log N) time and O(m + N) working storage. At most N cells occur
per level, and each overlap test visits at most six rectangles per part.
Wide envelopes, holes and the whole-sphere fallback trade selectivity for
bounded work.

`Ranges` adds each descendant interval and the singleton keys of all its
ancestors. Sort by start and merge overlapping or consecutive intervals.
There are at most (L+1)N ≤ 1,984 initial ranges, with O(NL log(NL)) time
and O(NL) storage. For a shared position its unique owner leaf has both
the stored cell and a query cell on its ancestor chain. One cell therefore
contains the other. The same argument applies to a witness in the buffered
query. The scan finds either orientation. Deduplicate visible references
and confirm with the actual `Intersects` or `WithinDistance` predicate.
This step removes envelope, buffer and coarse-cell false positives.

### Nearest neighbours

The two delegates keep ownership of cursors and visible rows in the model.
The first streams references from one inclusive range. The second returns
the exact `PlanarGeometry.Distance`, `SphericalGeography.Distance` or
`Wgs84Geography.Distance` to the same query position. Use the configured
radius when applicable. A stream allows early disposal, asynchronous
storage and cancellation without buffering a range. Open each cursor with
the caller's token, dispose it when enumeration ends and keep the snapshot
pinned until the search ends.

Start at level 16 with the position's cell and every edge and corner
neighbour. This groups the fourteen finer levels into descendant scans.
Repeatedly move to the parent and take its neighbourhood. The new ring
is the difference between the new and previous merged ranges. Neighbouring
cells have equal or touching parents. Therefore the neighbourhoods are
nested, including the ancestor keys, and a linear difference of the sorted
intervals suffices. Each key is read at most once. On a globe the final
face neighbourhood omits only the opposite root, which gets its own scan
if necessary.

An unseen shape must be outside the scanned neighbourhood. Otherwise
some cell containing a witness would have yielded its reference, by the
same ancestor argument as for region queries. On the plane take the
minimum remaining gap to the outer edges of the neighbourhood. Round
these edges towards the query and omit directions covered to the extent.
On the cube every unseen cell differs along some world axis by at least
one grid width 2/2^L from the central cell. This holds across faces
because grid intervals line up after signed permutations. Divide that
width by 2.5 to get a lower bound on the angular gap. A neighbourhood
inside one face has a closer bound. A path out of it crosses one of its
four edges first, so take the gap from the position to the edges of each
axis, less one cube unit for the projection. Divide it by the largest
gradient of that axis in the neighbourhood, √((1+u²)(1+u²+v²)) at the
largest |u| and |v|. Subtract the angular
guard and multiply by the radius or the WGS84 lower scale. Reduce the
resulting bound for either domain by a relative 10⁻¹² and another binary64
step, clamping at zero. This also handles underflow. Stop only when k
references are present and the lower bound **strictly exceeds** the k-th
exact distance, or all cells are exhausted. Equality must continue since
a smaller reference can still win a tie.

`SpatialCellIndex.NearestAsync` returns a `SpatialNearestResult`. Its `Matches`
array contains distinct `SpatialNearestMatch` values in ascending distance
and then ascending unsigned entry reference order. Each distance comes from
the exact callback in the units of the configured spatial metric.

Keep a max-heap of the best k matches, including positive infinity for
overflow. Replace the worst entry in place and track membership only
for those k references. Once
evicted, an entry cannot beat the improving cut-off on a later occurrence.
The same version must have the same distance throughout. `Candidates`
counts every visible cursor entry, including repetitions. Reaching the limit
stops enumeration immediately and returns `LimitReached` with the current
partial result, even if that entry happened to be last. Zero k skips the
scan, as does a zero limit, which flags incompleteness for positive k.

For C consumed entries, ranking costs O(C log(k+1)) time and O(k) space.
Distance and cursor costs belong to the callbacks. At most nine cells and
9(L+1) unmerged intervals are needed per neighbourhood. Across at most
L+1 levels the sorting and subtraction take O(L² log(L+1)) time and O(L)
additional live storage. Neither an empty index nor a sparse globe forces
an enumeration of empty leaves. A query can still read the whole index.

### Limits, failures and verification

| Code | Refusal |
|---|---|
| `InvalidExtent` | Planar axis with nonpositive extent, shape of the wrong domain or a nonplanar face in a planar operation |
| `OutsideExtent` | Original planar position outside the closed box, even with a buffer |
| `InvalidLevel` | Requested subdivision outside 0 through 30 |
| `InvalidCoveringLimit` | Budget outside its domain's bounds or a query covering larger than the configured limit |
| `MixedSrid` | Unequal identifiers, including zero versus a specified SRID and empty inputs |
| `UnsupportedSrid` | Negative planar identifier or geography identifier other than 0 or 4326 |
| `InvalidPosition` | Bare geographic coordinate outside longitude or latitude limits |
| `InvalidDistance`, `InvalidRadius` | Invalid threshold or radius, or a negative or NaN callback result |

A model that clamps must do so before lookup or insertion. A bare
`CellAt` position uses the definition's SRID. Null shapes or delegates
raise `ArgumentNullException`. Negative k or candidate limits raise
`ArgumentOutOfRangeException`. Cancellation raises `OperationCanceledException`.
Covering polls while walking parts, positions and pending cells. Nearest
search passes the token to both callbacks and checks it between candidates,
ranges and results. Cursor and distance failures propagate.

The Spatial tests alone reference Indexing. They check the real tree against
seeded full scans, including distance order and reference ties, and report
covering time, intervals, cursor entries, distinct references and exact
answers. Separate tests exercise coarse cells exhaustively, fine cells
across every seam, sampled covers at varying budgets, cancellation and
adversarial nearest layouts. The NativeAOT sample covers an antimeridian
line and searches its keys using a spherical distance callback.
