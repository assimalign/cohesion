# Database.Spatial design

## Family and ownership

The Database area root references both independent children. Spatial calls
Types for immutable coordinates and geometry structure.

```mermaid
flowchart LR
    Root["Assimalign.Cohesion.Database"] --> Spatial["Database.Spatial"]
    Root --> Types["Database.Types"]
    Spatial --> Types
```

| Assembly | Responsibility |
|---|---|
| `Assimalign.Cohesion.Database.Types` | Values, structural validation, SRIDs, interchange formats and tuple components |
| `Assimalign.Cohesion.Database.Spatial` | Planar validity, measurements, relations and its own coded exception |
| `Assimalign.Cohesion.Database` | Aggregates both children and supplies the model-independent engine contracts |

The public operations are stateless. The input tree is immutable, has at most
32 levels including rings and carries one SRID throughout. An operation owns
its integer coordinate buffers and releases all references on return.
`DatabaseGeography` has no planar overload. Passing a geometry explicitly
selects Cartesian semantics, regardless of its SRID. There is no reprojection.

## Topology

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
member independently. `GeometryValidity` describes the first failed condition,
including short or open paths built for diagnosis with `DatabaseGeometry.Create`.

## Exact decisions and numerical results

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

## Cost, limits and failures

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

## Independent checks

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
