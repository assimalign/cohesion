# The Declared SQL Dialect

## Spatial types and operations

| Declaration | Meaning |
|---|---|
| `GEOMETRY`, `GEOMETRY(subtype)`, `GEOMETRY(subtype,srid)` | Planar coordinates. SRID is metadata, from 0 through 2147483647. Plain input defaults to 0. A subtype alone leaves the SRID open. |
| `GEOGRAPHY`, `GEOGRAPHY(subtype)`, `GEOGRAPHY(subtype,srid)` | Longitude then latitude in degrees. The only stored SRID is 4326. An omitted SRID or an explicit 0 means 4326. Other identifiers are refused. |

The subtype is `POINT`, `LINESTRING`, `POLYGON`, `MULTIPOINT`, `MULTILINESTRING`,
`MULTIPOLYGON`, `GEOMETRYCOLLECTION` or `GEOMETRY` for any kind. Names ignore case.
All coordinates must be finite. Longitude must be in [-180,180] and latitude in
[-90,90]. The two axes are never exchanged. An explicit modifier applies to casts,
inserts and updates, including empty values. Plain WKT input to a constrained
column takes its declared SRID. An explicitly different SRID fails after
geography normalization.

SQL treats SRID 0 as 4326 for geography declarations, text, binary input,
geometry casts, parameters, defaults and `ST_SetSRID`. This relabels
coordinates without transforming them. Planar SRID 0 remains distinct.
For table columns, `INFORMATION_SCHEMA.COLUMNS.DATA_TYPE` reports
`GEOGRAPHY(POINT,4326)` for `GEOGRAPHY(POINT)`, `GEOGRAPHY(POINT,0)`
and `GEOGRAPHY(POINT,4326)`. Bare `GEOGRAPHY` stays unmodified.
Constrained geometry columns likewise report the declared kind and any SRID,
including `GEOMETRY(POINT,0)`. Bare `GEOMETRY` stays unmodified.

A domain such as `CREATE DOMAIN pt AS GEOMETRY(POINT,4326)` keeps both
constraints. A SQL domain over that domain inherits them too. Assignments,
defaults, casts and SQL function arguments and results apply the spatial
constraints before domain checks. Parent checks run before child checks.

`CREATE TABLE AS` preserves the subtype and SRID of a direct column reference
or a cast to a constrained type. An expression without a declared modifier
such as `ST_Point(1,2,4326)` produces a plain column. Its first value does
not determine the column's constraints.

Use a typed literal such as `GEOGRAPHY 'POINT(1 2)'`, an assignment, `CAST` or
`::`. Text input is WKT or EWKT, for example `'SRID=4326;POINT(1 2)'::geometry`.
Text output is EWKT. A `BYTEA` cast reads WKB or EWKB and writes EWKB.
A cast from geometry to geography assigns 4326 to an unspecified planar SRID
and validates the coordinates. The reverse cast preserves the SRID.
No cast or SRID setter transforms coordinates. Use the GeoJSON functions
for geometry objects. The spatial functions, operators and casts propagate NULL.

| Call or operator | Result |
|---|---|
| `ST_GeomFromText(text [, srid])`, `ST_GeomFromEWKT(text)`, `ST_GeogFromText(text)` | Read text into the named family. An explicit argument sets the resulting SRID. |
| `ST_GeomFromWKB(bytea [, srid])`, `ST_GeomFromEWKB(bytea)` | Read binary geometry. |
| `ST_GeomFromGeoJSON(text)` | Geometry with SRID 4326. |
| `ST_MakePoint(x,y [, z])`, `ST_Point(x,y [, srid])` | Geometry point. Supplying a non-NULL Z reports CS05057. |
| `ST_MakeEnvelope(xmin,ymin,xmax,ymax [, srid])` | Rectangular geometry polygon. |
| `ST_SetSRID(value,srid)` | Relabel the whole tree in the same family. |
| `ST_AsText(value)`, `ST_AsEWKT(value)`, `ST_AsBinary(value)`, `ST_AsEWKB(value)`, `ST_AsGeoJSON(value)` | WKT, EWKT, WKB, EWKB or a GeoJSON object as text. |
| `ST_X(point)`, `ST_Y(point)`, `ST_Z(point)` | A double or NULL for an empty point or absent ordinate. Other kinds fail. |
| `ST_SRID(value)`, `ST_GeometryType(value)` | Integer identifier and kind name such as `ST_LineString`. |
| `ST_IsEmpty(value)`, `ST_IsValid(value)` | No positions, or valid topology in the selected family. |
| `ST_Distance(a,b [, use_spheroid])`, `a <-> b` | Minimum separation, NULL for an empty operand. The operator evaluates each row. |
| `ST_Area(value [, use_spheroid])`, `ST_Length(value [, use_spheroid])` | Shell area less holes, or length of line components. Empty inputs give zero. |
| `ST_Intersects(a,b)`, `ST_Disjoint(a,b)` | Share a position, or its complement. Geography intersection uses the PostGIS spherical tolerance of 0.00001 m. |
| `ST_Contains(a,b)`, `ST_Within(b,a)`, `ST_Covers(a,b)` | All of b lies in a. Contains and within also require common interior. Covers includes the boundary. |
| `ST_DWithin(a,b,distance [, use_spheroid])` | Inclusive nonnegative finite distance threshold. |
| `a && b` | Closed bounding boxes overlap. Geography supports two points or an empty operand. |

Use valid shapes for predicates and measures. An empty operand makes predicates
false except for disjoint. Both operands must have the same family and SRID,
including empty shapes and planar SRID 0. Geometry uses coordinate units and squared
coordinate units, even at SRID 4326. Geography uses WGS84 metres and square
metres. Only geography accepts `use_spheroid`. It defaults to true. False
selects the PostGIS mean-radius sphere. Geography edges are minor great-circle
arcs and rings enclose the smaller region.

Spatial values have no SQL comparison or ordering. This includes `=`, `<>`,
ordered comparisons, `DISTINCT`, `GROUP BY`, `UNION`, `INTERSECT`, `EXCEPT`,
`ORDER BY`, window `PARTITION BY`, `MIN`, `MAX`, B-tree keys, primary keys and unique keys.
`UNION ALL` appends rows without comparing values. A result column keeps its subtype
and SRID when both operands declare the same pair. Otherwise it has the plain
spatial type. `INTERSECT ALL` and `EXCEPT ALL` still compare rows and are refused.
A spatial window partition key fails at planning with `CS05057` even on an empty table. Order by
a numeric measure such as `position <-> ST_Point(0,0)` instead.

| Diagnostic | Meaning |
|---|---|
| CS00005 | Bad subtype, SRID or type modifier |
| CS02022 | Invalid spatial input, including a codec reason |
| CS02055 | Wrong subtype, mixed SRIDs or incompatible operands |
| CS05057 | Unsupported dimensions, kind pair, comparison or key |

### Differences from PostGIS

Cohesion matches PostGIS in assigning SRID 4326 to geography with SRID 0.

- PostGIS supports additional shapes and Z/M coordinates. Cohesion stores only the seven two-dimensional kinds above.
- PostGIS uses a spatial reference catalog. Cohesion accepts nonnegative signed 32-bit planar identifiers and only 4326 for geography after normalization.
- PostGIS can normalize out-of-range longitude or latitude. Cohesion refuses it.
- PostGIS can assign a constrained column's SRID to an already constructed geometry with unknown SRID. Cohesion checks a constructed planar value's identifier including 0.
- PostGIS text casts print hex EWKB. Cohesion prints EWKT and includes the identifier even for SRID 0 in extended output.
- PostGIS supports output precision and binary byte-order options. Cohesion uses the shared round-trip number format and little-endian binary output.
- PostGIS supports additional JSON input types and CRS options. Cohesion accepts a geometry object in text and uses the shared GeoJSON codec with SRID 4326 on input.
- PostGIS limits several accessors and predicates to geometry. Cohesion also supports geography point access, kind, validity, contains, within and disjoint.
- PostGIS can implicitly convert between some argument types. Cohesion requires one family per pair and an explicit cast to change families.
- PostGIS geography `<->` uses the sphere. Cohesion uses the same WGS84 spheroid as two-argument geography distance.
- PostGIS reads the nearest rows from an index only for `<->`, for an origin of any shape and
  without a LIMIT too. Cohesion also reads them for `ST_Distance`, but needs one point, a LIMIT
  and an ascending order. See [nearest rows](#nearest-rows).
- PostGIS computes geocentric boxes for geography. Cohesion refuses nonempty non-point geography pairs for `&&` because the shared library has no such envelope.
- PostGIS supports spatial comparisons and grouping. Cohesion refuses them and spatial B-tree keys.

## Spatial indexes

```sql
CREATE INDEX [IF NOT EXISTS] name ON t USING SPATIAL (col)
    [WITH (xmin = n, ymin = n, xmax = n, ymax = n)]
```

`SPATIAL`, `xmin`, `ymin`, `xmax` and `ymax` remain identifiers. Use one
stored GEOMETRY or GEOGRAPHY column, including a domain over either type
(CS05111 for other types). UNIQUE, multiple keys, expressions, ASC, DESC,
NULLS, INCLUDE, WHERE and unknown, duplicate or nonliteral options are syntax
errors (CS00003). Specify all four finite numeric bounds in any order, with
xmin < xmax and ymin < ymax. A partial, nonfinite or inverted box also fails
with CS00003.

Rows of any number can be indexed. When the index entries exceed
StatementMemoryBudget, CREATE INDEX sorts them in temporary files. It refuses
with CS05067 only where the engine has no temporary space, which an in-memory
engine gets from an explicit TempDirectory. FULLTEXT indexes and ALTER TABLE
statements that rewrite the table build these indexes the same way.

GEOMETRY requires a declared SRID (CS05112). Zero counts. The closed extent
is required except at SRID 4326, where omission means (-180 -90, 180 90).
A shape can extend beyond the box. GEOGRAPHY uses the whole sphere at 4326
and accepts no box. A missing required box or a box on geography gives CS05113.

PostGIS uses `USING GIST` and supports operator classes. Here only
`USING SPATIAL` selects a spatial index and there are no operator classes.
SQL Server requires a geometry bounding box and takes none for geography.
Cohesion allows the planar 4326 default and uses the four WITH options above.

A top-level AND term in WHERE can put the indexed column
on either side of `ST_Intersects`, `ST_Contains`, `ST_Within`, `ST_Covers`,
`ST_DWithin` or planar `&&`. Supply a literal or parameter for the other
shape. Geography distance accepts both values of `use_spheroid`. Candidate
rows are checked for visibility and the complete WHERE condition is applied.

For SELECT, subqueries and join inputs, a unique B-tree seek wins when
WHERE binds every key by equality to a literal or parameter. Otherwise,
if WHERE narrows the chosen B-tree, SQL compares its range count with the
spatial posting count bound. Each spatial candidate counts twice on a
clustered table. An incomplete B-tree count is extended once before it can
beat the spatial index. The lower cost wins, using the planner's estimate
if the extension hits a resource limit. Ties keep the B-tree. An eligible
spatial index wins over a scan or an unbounded index.

EXPLAIN shows SpatialIndexScan or explains why the spatial index was
unused. It identifies a unique seek or shows both counts when comparing
indexes. A count marked `>=` is a lower bound.
EXPLAIN ANALYZE also reports overflow_candidates. The exact plan handles
mismatched SRIDs (checked again for each parameter binding), NULL, empty or
invalid inputs, a negative or nonfinite distance, an invalid spheroid option,
a whole-domain covering, a query that could exceed the ST_Covers collection
budget, an unavailable snapshot or a conjunct that might otherwise hide a
row error. Existing binding errors still apply. Geography `&&` always uses
exact evaluation, including the unsupported non-point case.

### Nearest rows

```sql
SELECT name FROM places WHERE open ORDER BY position <-> @here LIMIT 10
```

This reads the rows nearest to an origin from the spatial index. `origin <-> col`,
`ST_Distance(col, origin)` with two arguments, and an output alias or position for
one of them are the same order. The rows and their order are those of the sort. Equal
distances keep the order that they have without the index. NULL and empty shapes
have no distance and take the place of NULL, first unless `NULLS LAST` says otherwise.
When the ordinary plan reads in clustering order, the search preserves that order
within ties. A tie across the last requested place calls for the ordinary sort.

The index serves a SELECT from one table when all of these hold:

- The distance is the only ORDER BY key and it ascends.
- The origin has only literals and parameters. It is one point with the SRID of the
  column. For GEOMETRY it lies inside the extent of the index.
- LIMIT is at least 1. LIMIT and OFFSET are literals or parameters, and their sum is
  at most 4,096.
- The SELECT has no DISTINCT, grouping, row lock, subquery, outer reference or
  volatile expression.
- WHERE does not bind a unique key and does not use a full-text index.
- The index is visible to the statement. A SNAPSHOT transaction does not see an index
  that was created after it began.
- The table is large for the page. A scan of about 730 rows is enough for LIMIT 1,
  1,200 for LIMIT 10, 5,500 for LIMIT 100 and 49,000 for LIMIT 1000. A WHERE that
  uses another index counts the rows of that index, and needs fewer unless the
  index covers the statement.

WHERE is checked for each row that the search reads. An error that WHERE or an output
would raise for another row does not show. If WHERE refuses most rows near the origin,
the search stops early and the statement sorts. The search uses at most a quarter of
the estimated work of the sort. It also stops when the statement has no memory for it.

EXPLAIN shows SpatialNearestScan with `nearest`, the number of rows, and `work_limit`.
Otherwise the row of the access path gives the reason after `NEAREST unused:`. EXPLAIN
ANALYZE adds `candidates`, the postings read, or says that the search gave up. The
rows that it read then count for the access path too.

`COHESION_SCHEMA.INDEXES` shows `SPATIAL` for geography or
`SPATIAL (xmin ymin, xmax ymax)` with the effective geometry bounds in
DIRECTION. NULL_PLACEMENT is NULL. Drop the index before dropping its column
or removing a declared planar SRID.

## Set-operation and nested-loop spooling (#1789)

UNION ALL, UNION, INTERSECT and EXCEPT, including ALL, can spill on their existing
statement-memory refusal. Operands finish in order and convert to the common type before
comparison. UNION ALL keeps operand order; UNION keeps the first occurrence. INTERSECT
and EXCEPT keep left order and the original qualifying spelling under the common collation.
INTERSECT ALL keeps the first min(m,n) left copies; EXCEPT ALL keeps the copies after the
first n. NULL keys compare equal. ORDER BY, DISTINCT, LIMIT, CTAS and CTE consumers retain
their existing semantics. Ordered DISTINCT over a spilled result can also spill its seen set.

Nested-loop inners can spool filtered rows once and reread them for each outer row.
RIGHT preserves its written right input. FULL requires a hash key and accounts for
matches on both sides. A FULL join without a mandatory equality reports CS05070.

File engines use their configured temporary space; in-memory engines need an explicit
TempDirectory. Fitting statements keep their original charges and allocations. Internal
stages share the statement quota and release at operator or statement exit, including
error, cancellation and disconnect. They do not consume the eight live client-result slots.
A final spilled result still does. Startup sweeping removes crash leftovers. EXPLAIN
ANALYZE adds spill bytes and runs only when a stage actually spills.

| State | Capacity |
| --- | --- |
| UNION ALL and operand-order runs | Chained logical rows including an internal ordinal where present |
| UNION duplicate keys | Shared hash partitions, eight partitions per level and at most eight levels, then ordinal ordering |
| INTERSECT/EXCEPT counts and representatives | Both sides partition by comparison hash; bounded local counts/seen sets; survivors return to left ordinal order |
| Nested-loop reader | One live allowance of 8,192 + L + 256 + 2D bytes per staged buffer, for largest record L and decoded row cost D; each pass opens a fresh independent page and record destination |
| Stage handoff | Fixed workspace; at most 65,536 bytes beyond the statement grant |
| Excluded values and contexts | Deferred collations, mixed comparison families per set column, unsupported codec cells or insufficient workspace, reference-observing catalogs, excluded window ledgers and joined DML keep their existing refusals |

The value-identity exclusion covers catalogs with reference-bearing or pseudo-type
application/SQL parameters, application casts or checked domains, including unused
registrations. Such callbacks can observe aliases that a value-only codec cannot preserve.
Spill eligibility stays fixed from the start of planning for the statement, including
window admission across concurrent DDL.
Except for statement quota exhaustion on chained records, a temp failure following a new operator handoff retains the original CS05067 and message,
with its cause attached as exception data. A relation-cache read keeps its located CK05 code
only before any new handoff has recorded a refusal. No diagnostic identity or persistent format changes.

## Retained SELECT output spooling (#1789; #1838)

Unordered root SELECTs, ordered index scans (primary or secondary), unordered CTAS source roots and
unordered GROUP BY output spool on the existing memory refusal. Independent nested
SELECTs inherit the outer statement's spill permission; derived/view/CTE caches retain
their runs and decode rows in encounter order. Fitting results, observed unordered order,
volatile calls, sequence values, the first expression error and RecordsExamined are
unchanged. File engines use their configured temporary space; in-memory engines require
an explicit TempDirectory. Membership vectors can spill at child or vector admission. Recursive CTE working rows, shared results
and UNION duplicate state can spill at their existing memory boundary. Excluded window and joined-DML owners retain their existing paths.
INSERT SELECT and CREATE TABLE AS can spool eligible SELECT sources. INSERT SELECT shares
StatementMemoryBudget between its source, write batch and RETURNING rows (#1828).

| Retained output | Capacity |
| --- | --- |
| Sequential output/cache run | One encounter-order run with chained rows. For encoded length L and decoded cost D, 9,984 + L + 24 + 2D must fit the grant |
| Sequential writer and encoding scratch | A reusable buffer grows with row width. The fixed allowance for the initial writer and buffer is 26,392 bytes. |
| Delivered reader | Workspace plus retained decoded rows and one old/new decoding overlap fit the grant; scalar/EXISTS readers reserve workspace plus two decoded-row allowances on the outer live ledger; materialized group-input and relation-cache readers reserve W + 4D + 64C there, with workspace W, decoded-row cost D and column count C, including conversion overlap |
| CTAS source copy | Existing source/batch charges when fitting; after copy refusal, consumed source-cell payloads release before batch admission. The fixed batch may use at most 520,472 B beyond the grant after refusal; 64-row write brackets are unchanged |

No sort is added to unordered delivery. A spooled result starts reading on enumeration,
supports rewind, and releases files on result/session/engine disposal and every server
delivery exit. Early enumeration disposal frees its cursor. Quota, floor, integrity and
temporary I/O failures retain located CK05 codes; codec/record/reader refusals retain
CS05067. Only returned spilled results consume the eight client-result slots; relation caches,
scalar/EXISTS bodies and CTAS source spools remain internally owned. EXPLAIN ANALYZE uses the existing spill
byte/run fields on the operator that spilled, including beneath a sequence scope. Nested hash
joins under a permitted spill root print hash_budget=spill_on_refusal even when nothing spills. Temporary files have no
durable catalog or journal representation; startup sweeping removes crash leftovers.
Staged unordered join sources report their run even when final output fits.

## Indexed hash join spilling (#1789, SQ-L3b, #1850, #1851)

Eligible root INNER, LEFT, RIGHT and FULL hash joins spill on the existing memory refusal,
including when another operator owns part of the grant. File engines use their temp space;
in-memory engines need an explicit TempDirectory. The minimum grant is 256 KiB. Quotas,
the free-space floor, damage and I/O retain located CK0500x. Unsupported shapes keep CS05067.

A mandatory equality can use computed operands on either or both sides, including
CASE, COALESCE, arithmetic, CAST and typed functions. Hash joins evaluate each
operand once per input row. The build stores the result with the row and each
probe keeps its result while scanning candidates. Equal numeric values and text
equal under the resolved collation share a hash. NULL keys never match.

The build is sorted once by unsigned composed hash and insertion ordinal into an indexed
run. The merge allowance grows to fit the largest original encoded row plus 48 bytes.
Stored operands count toward memory and temp limits and can span chained pages.
An exhausted statement temp quota raises CK05002. Without a temp directory, a hash join
that exceeds its memory grant raises CS05067 for column keys and computed keys alike.
Each decoded build record and its 152 bytes of chunk overhead must fit one quarter
of the grant. Probes read only the chunks for their hash through the cache and
decode only records with that hash and a valid key. Each candidate passes the same
checks as at seal. The lookup itself writes no temp records. Equal-hash groups stream across any number of
chunks in descending ordinal order; joins have no repartitioning or skew depth limit.
FULL uses an ordinal bitmap and sorts unmatched rows by build ordinal, NULL keys included.
Results retain fitting order, NULL extensions, candidate counts, calls and the first error.
Near a refusal boundary the process hash seed can affect directory growth at Seal, cache
admission against the actual largest chunk, and FULL's unmatched sorter near CK05002.
Probe chunk reads (hash_join_probe_chunk_reads), and spill_runs and spill_merge_passes for FULL
and non-FULL builds in multi-join plans,
can vary by process. Rows, order, JoinCandidatePairs, RecordsExamined, calls and the first
evaluation error retain fitting semantics.
Residual ON terms, WHERE and projections remain in the caller. Correlated/lateral inputs,
deferred collations and application binary build cells exclude hash-build spill.
Join-output DISTINCT also excludes it. Eligible nested-loop buffers
can still spool. A hash beside a nested loop or a step that reads by an index can spill as well.
Probing does not encode payloads.
Retained left inputs and intermediate outputs of a normalized join tree use the same
chained row format when they spill. An application-produced binary probe cell
still refuses CS05067 if the input must stage.
Final result spooling is described above. Eligible windows can spool a partition larger than the remaining grant. Excluded window families retain their existing refusals.

Sorting shares the exact temporary statement and physical quota. FULL can stage already
evaluated output/key records until its unmatched sort releases the grant. Top-N ties keep
input ordinal order; the collector then uses the ordinary sorter.
Once no spilled FULL owes its unmatched grant, a collector receives only the grant left after
other operators' reservations: the spilled join's cache, probe scratch and any staged reader.
Near the minimum grant this refuses CS05067.
Deferral lasts while any spilled FULL still owes its unmatched grant. Buffer spills never
create that debt. Seal releases consumed pages as the packed index grows. For an index
of P pages and C chunks, allow P + 48 + ceil(52 × C / 8,160) pages, plus any other live
inputs of the statement. Prefix handoff, arena consolidation and FULL unmatched sorting
can set the statement peak separately. The default statement quota is a quarter of the engine's
quota and at least four grants.

EXPLAIN ANALYZE reports spilled_bytes (largest physical snapshot), spill_peak_bytes (owner
high-water mark), spill_runs (sorter runs written, including a consolidated prefix after the arena gives way), spill_merge_passes (sum of merge depths)
and hash_join_probe_chunk_reads (chunk loads during probing, excluding build and
unmatched work). With separate sort metrics, hash owner byte/run/merge fields have a hash_
prefix. Physical fields do not count cumulative I/O. Joins do not report batches or replay
passes. Aggregation's hash_spill_batches and hash_spill_passes keep their meanings when an
aggregation also spills. Fitting joins keep base representation, charges and allocations.
Each analyzed hash build reports hash_budget=spill_on_refusal or no_spill from its executed
permission, and hash_status=fitting, spilled or not_used (a hash on derived text or CHAR
whose step ran as a nested loop, or a hash that was not complete when its join started again).
A join that started again shows its written order as `WrittenOrder`. Plain EXPLAIN uses
spill_on_refusal_if_eligible for configured spilling.
An unbuilt analyzed hash step still reports its executed permission; zero-candidate hash actuals remain NULL.
Non-hash steps keep hash_budget=no_spill. Fitting descriptions keep base text apart from the hash_budget value, which reports the step's permission, and the added hash_status field. A spilled JoinPlan uses "bounded hash" in place of "bounded in-memory hash".

## Plain GROUP BY and hash DISTINCT spilling (#1789, SQ-L3a)

An eligible root GROUP BY or streamed scan/system-view unordered SELECT DISTINCT spills on the existing statement
grant boundary. Existing groups keep accumulating; new-group inputs partition by hash,
with eight partitions per level and at most eight levels. Exhausting that bound is
CS05067 with a repartitioning-limit message. A single existing skewed group never spills;
its live state must still fit. In-memory engines require an explicit TempDirectory.

Spilled and fitting results have the same first-seen group order, first complete DISTINCT
representative, collated spelling, calls, sequence state, first expression error and visits.
Keys, FILTER and accepted arguments evaluate once before writing evaluated values. Completed
groups pass through one external ordinal sort before HAVING and projection. Unordered output
appends to an input-order spool without another external sort. An unordered
LIMIT/OFFSET also stops projection and sequences at the fitting boundary.

| Row/state shape | Capacity |
| --- | --- |
| Scalar key + COUNT(*) | 352 B per live group; 8,000 groups exceed ten 262,144 B grants and complete with default quotas |
| Native COUNT, floating SUM/AVG, exact SUM/AVG with a proved bound, fixed-width MIN/MAX (numeric, temporal, boolean, UUID), BOOL_AND/BOOL_OR/EVERY | Spillable; fixed state stays charged. Text/CHAR and binary MIN/MAX states and inputs retain CS05067; fitting states can spool their unordered output. COUNT(x) partitions nullness only. Exact SUM/AVG require argument magnitude times a fifth of the physical statement temp quota to fit Decimal. Floating SUM/AVG replay typed inputs in scan order and require a fixed input family and nonvolatile input, grouping keys, arguments and filters |
| Stored integer columns, declared integer calls, sequences, stored bounded NUMERIC columns/casts, numeric constants | Can establish the exact SUM/AVG magnitude proof. Pseudo-type calls, derived/Null-typed columns, unbounded NUMERIC and unproven compound inputs retain CS05067 |
| Encoded row | Logical records may span fragments. The partition reader and ordinal merge share the grant, including a page and the largest logical record per active read head. |
| Input-order output spool | The projection, encoding and decoded overlap must fit the remaining grant. |
| Direct window-over-group owners | Eligible windows inherit hash-group input/output spilling (#1789). Unsupported group state retains its existing refusal |
| STRING_AGG/ARRAY_AGG, aggregate DISTINCT/ORDER BY, statistical/application accumulators, grouping sets | Existing refusal/ownership; independent nested relation bodies inherit SELECT permission through retained SELECT output spooling |
| Deferred collation, second key family, unsupported cells or application-binary cells | CS05067 |
| Join-output hash DISTINCT | Existing memory refusal; join execution is unchanged in SQ-L3a |
| Subquery-bearing group inputs/expressions or unproved MIN/MAX argument families | Existing refusal; hash eligibility remains conservative |

The ordinal reader and a downstream sort share the statement memory grant. Source, partition,
ordinal and downstream sort files share one physical statement quota, including overlapping
runs. Temporary CK0500x failures are located and leave the session usable. Success, refusal,
error and cancellation release the files through the existing result/session lifecycle;
startup sweeping handles leftovers after an abrupt stop. EXPLAIN ANALYZE adds
hash_spill_batches and hash_spill_passes and the existing byte/run/merge fields. When both
hash and downstream sorting spill, hash-prefixed byte/run fields describe the hash phase.
Hash batches/passes vary between processes with the hash seed; a statement near the eight-level
limit may complete in one process and retain CS05067 in another. Hash keys require equality
families and the row codec, with no index-backed collation requirement.

## Root ORDER BY and ordered DISTINCT spilling (#1789, SQ-L2b)

At the root of a plain SELECT, ORDER BY and ordered DISTINCT may use temporary runs when
the statement grant would refuse. Stable ties, DISTINCT's first sorted representative,
volatile/sequence evaluation, access paths and pagination are unchanged. In-memory engines
need an explicit TempDirectory; file engines use their configured temp space. Fitting sorts
retain their existing path. OFFSET + LIMIT heaps can spill too; delivered results decode
lazily and can be read repeatedly or concurrently until disposed, the session closes, or
the engine is disposed. A later statement does not invalidate them. Callers of ExecuteAsync
must dispose results, including after completing or cancelling an enumeration. Cancellation
releases only that enumeration's cursor. A real temporary read failure releases the result
and every reader observes the same coded failure. A session permits eight undisposed spilled
results; a further spill refuses CS05067 until one is disposed. Active reader workspace and retained decoded rows per
result, including one row of decoding overlap, cannot exceed its sort grant. A new reader that would exceed it refuses CS05067 at
its first MoveNextAsync, reporting live and requested bytes without affecting other readers.

A statement with an array operation, SQL/JSON or a regular expression sets 1/8 of
StatementMemoryBudget aside for these expressions if it may use temporary files. The other
operators then move to files at 7/8 of the budget. State that cannot move, such as the values
of STRING_AGG and ARRAY_AGG, gives CS05067 at 7/8. An expression that needs more than this
share for one row can give CS05067 or CS05094. Nothing is set aside without a temporary
directory or with a StatementTempSpaceQuota of zero.

CS05067 remains for excluded correlated frames,
recursion, grouping sets, deferred subqueries,
ordered aggregates, ordered sequence deferral, and
buffers belonging to operators preceding the root sort that have no handoff.
Window and SQL/JSON owners keep their specific grant codes when they fill first.
INSERT SELECT can spill its source. Joins below a write and sorts below LockRows
can use temporary files. Selected writes stay in memory. A retained buffer that
exceeds the statement grant can refuse with CS05067. Spill also refuses CS05067 without
temp space, for a nonfixed ordering collation, an unsupported row/key family, a binary value
returned by an application function (including through CASE or a projected cell), or
insufficient reader and merge workspace. Binary columns, binary parameters and built-in
binary results remain eligible. Fitting statements keep their existing results.
A statement also refuses before publication if one reader and its maximum decoded row,
including decoding overlap, would exceed the grant.

When ordered DISTINCT over a spilled result fills its seen set, it can sort the computed
rows' comparison keys and restore the first representatives to their original sorted order.
This preserves spelling, numeric representation and stable ties before OFFSET and LIMIT.
The key and merge workspace must fit the statement grant. The additional runs share the
statement temp quota and report CK05002 if it is exhausted.

Temporary rows use consecutive fragments of at most 16,384 bytes under one length.
Only physical 8,192-byte pages count against quota. Each reader reserves its page and
the largest logical record in its run. A sort starts with a sixteen-way allowance
and can reduce fan-in to two. A phase that starts at sixteen inputs must first
admit sixteen pages and sixteen 16-byte headers within the grant less 32,768 bytes.
For a record of width B (key, row and 16 framing bytes), the two-way merge
requires max(65,536, 32,768 + 2 × (8,192 + B)) bytes.
CS05067 names the encoded row size and budget when one row cannot fit.
Once a chain is admitted, insufficient statement temp quota reports CK05002.
The limit on durable rows still applies to a CREATE TABLE AS destination.

The default physical statement quota is a quarter of the engine's quota and at least four
grants. At a quota of four grants, ten grants of 20- and
50-character ASCII rows complete; session and declared-script CTAS also complete ten grants
of 20-character ASCII input. Twenty three-byte characters fit six grants but seven
refuse CK05002 (6.66 grants of payload before rounding). Width, framing, run tails and
intermediate merges determine capacity. CK05001 (engine quota), CK05002 (statement quota),
CK05003 (free-space reserve), CK05004 (temp integrity), CK05005 (unavailable temp I/O) and
CK05006 (sort record bound) are located statement/delivery errors and release temporary
files without taking the database offline or aborting an explicit transaction. Temporary
close failures retain CK05005 during evaluation; cleanup after completed wire delivery
is counted by storage and does not replace completion. EXPLAIN changes no fields; EXPLAIN ANALYZE
adds spilled_bytes, spill_peak_bytes, spill_runs and spill_merge_passes only after a spill.
SqlSortSpillConformanceTests is the executable differential, lifetime, memory and wire corpus.

## COPY TO STDOUT

`COPY table [(column, ...)] TO STDOUT [WITH] [(option, ...)]` exports a physical table
in written column order. With no list, COPY exports live columns in catalog order
and omits both kinds of generated column. Naming a generated column in the list
fails during planning with CS01005 (SQLSTATE 42P10), before any output. Use
`COPY (SELECT g FROM t) TO STDOUT` to export a generated value. Row order is
unspecified. Column binding is case-insensitive and HEADER uses the catalog spelling.

`COPY (query) TO STDOUT [WITH] [(option, ...)]` exports the ordinary SELECT result,
including its output names, aliases, row order and access to views. The source accepts
set operations, grouping parentheses, ORDER BY, scalar subqueries in LIMIT and
WITH or WITH RECURSIVE. Write projections and aliases in the query itself. A column list
after its closing parenthesis fails with CS00003. Parameter references use ordinary SELECT
syntax. The embedded and remote COPY calls take statement text and supply zero parameters.

Both forms use the same field encoder and options. COPY and option words are
contextual identifiers. Parenthesized options support FORMAT text/csv, DELIMITER, NULL,
HEADER [boolean], QUOTE, ESCAPE, FORCE_QUOTE * or (columns), and ENCODING UTF8/'UTF-8'/UNICODE.
Scalar option arguments accept strings, words and signed numbers. Unquoted option words fold to
lowercase; quoted option names and FORMAT values preserve case and must use the lowercase spelling.
Canonical rendering spells out resolved defaults. Legacy unparenthesized options are excluded
with CS00003. Unknown, repeated or incompatible options use CS01070; duplicate output columns
and FORCE_QUOTE columns outside the output use CS01071. Missing columns retain CS01015.

Defaults: text format, tab delimiter, `\N` NULL, no header, UTF-8 without BOM, LF record ends.
CSV defaults to comma delimiter, empty unquoted NULL, double-quote QUOTE and matching ESCAPE;
FORCE_QUOTE defaults to no forced fields. HEADER accepts omitted/true/on/1 and false/off/0,
including quoted/signed/zero-padded integer forms. Encoding aliases follow PostgreSQL's ASCII
case/punctuation cleanup and 63-byte name limit, but accept UTF-8 only. Delimiter/quote/escape
must each be a nonzero single ASCII byte.
Text forbids backslash, dot, lowercase letters and digits as delimiters. Both formats forbid
CR/LF delimiters and CR/LF/NUL in the NULL marker; NULL cannot contain the delimiter or CSV quote.
QUOTE/ESCAPE/FORCE_QUOTE require CSV. Options are validated independent of written order.
These rules follow local PostgreSQL `src/backend/commands/copy.c:389-473,581-780,817-980` and
`src/common/encnames.c:194-197,519-560`.

Text escapes backslash, delimiter, backspace, form feed, LF, CR, tab and vertical tab. NULL is
written verbatim. A custom text NULL marker can also be the spelling of an ordinary value.
For example, the marker `nil` makes both SQL NULL and the string `'nil'` produce the bytes
`nil`. CSV quotes fields matching the NULL marker or containing delimiter, quote,
CR or LF; it also quotes a single-column `\.`. Inside quotes, quote and escape characters are
prefixed with ESCAPE. FORCE_QUOTE affects non-NULL data only; headers use ordinary escaping.
This follows PostgreSQL `src/backend/commands/copyto.c:231-250,1443-1708`.

An array is one field. Both COPY forms apply the field rules to the complete
PostgreSQL brace spelling, including any quotes and backslashes protecting
elements. For example, `{"a,b",NULL,"","NULL"}` becomes
`"{""a,b"",NULL,"""",""NULL""}"` in default CSV. A NULL array uses the COPY
NULL marker and an empty array writes `{}`. Boolean elements use `t` and `f`.
The PostgreSQL fixture compares UTF-8 output including record terminators for
every supported element type. COPY FROM is unavailable for all types (CK00001).

Scalar values use the engine's actual `CAST(column AS TEXT)`, including application casts and domains.
Representation differences from PostgreSQL output functions are deliberate: BOOLEAN is
TRUE/FALSE instead of t/f; CHAR loses trailing padding through CAST; temporal fractions can
retain seven tick digits instead of PostgreSQL's six microsecond digits; TIMESTAMPTZ retains
the stored offset with `hh:mm` spelling rather than the session timezone and PostgreSQL's
abbreviated hour-only offset; INTERVAL has the engine's day/time-only, tick-precision range.
REAL/DOUBLE use invariant .NET shortest round-trip spelling, which can differ in exponent case,
notation threshold or selected shortest digits. COPY TO emits the stored canonical spelling of JSONB
and the original spelling of JSON before applying text or CSV field escaping. BYTEA uses PostgreSQL's default
lowercase `\x` hex spelling, without its configurable escape output. Integers, declared NUMERIC
scale, TEXT/VARCHAR, DATE and UUID have the same ordinary spelling within engine type ranges.
Custom casts own their representation; malformed UTF-16 output refuses with existing CS05045. No PostgreSQL binary compatibility is implied.

Files, PROGRAM, binary, direct table-form exports of views and COPY FROM use CK00001. PostgreSQL's file
privilege alternative is `src/backend/commands/copy.c:74-110`; Cohesion deliberately refuses it.
COPY inside BEGIN uses CS04075. Embedded consumers use SqlDatabaseSession.CopyToAsync;
remote consumers use SqlConnection.CopyToAsync with a bounded delivery window.
Ordinary Execute/Query has no export sink and refuses COPY with CS05096.

SELECT INTO fails with CS01077, `COPY (SELECT INTO) is not supported`. A utility command
fails with CS01078, `COPY query must not be a utility command`. Both messages follow
the PostgreSQL 16.15 backend check. Its grammar also rejects direct utility commands
before that check. PostgreSQL executes INSERT, UPDATE and DELETE with RETURNING and permits a
data-modifying CTE in the source. These forms receive CK00001 here. COPY of standalone VALUES
receives CK00001. Use a SELECT over a VALUES source instead. EXPLAIN COPY retains CK00001.
[PostgreSQL COPY grammar](https://github.com/postgres/postgres/blob/7d3e000c5961a544302072058a1184e9a588837b/src/backend/parser/gram.y#L3323-L3338),
[query planning and refusals](https://github.com/postgres/postgres/blob/7d3e000c5961a544302072058a1184e9a588837b/src/backend/commands/copyto.c#L450-L570).

One statement snapshot covers binding, row reads and delivery. Query export materializes
the result against the SELECT statement memory budget before sending CopyStart. A spillable
result that exceeds its grant uses statement temporary space. When memory and spill headroom
cannot admit the result, COPY returns CS05067 before the first output frame.
Remote delivery allows eight outstanding frames of up to 16 KiB each. After every eight
destination writes the client acknowledges the cumulative frame count. Completion does
not wait for final credit. A full window waiting 30 seconds without progress ends the
session with CS07001. Invalid acknowledgments end it with CS07002.
The byte buffer fills across rows. The table producer retains one row, one nonlocking
page pin, a reusable row encoder and the table-scoped iterator's 8-byte entry per table page.
It takes no writer, row or object locks. Its physical iterator visits only the target's data
pages, excluding unrelated tables and indexes. Embedded statement execution shares COPY's session
admission; overlapping statements and transaction controls are refused.
Backpressure, cancellation, disconnect and destination exceptions release statement admission,
snapshot and buffers. Concurrent commits remain invisible to the export. A destination can
contain partial output on failure. A statement Error before CopyStart preserves the connection and transaction. Late Errors
retain their diagnostics but discard the incomplete transfer, including any pending acknowledgment.
Cancellation, malformed/incomplete responses and destination failures discard the
rental. Remote COPY drains the statement Ready status.
Blank text in a COPY frame receives CS00003 ParseFailure and keeps the session. A peer closing
while an acknowledgment is awaited is recorded as PeerClosed. Destinations must honor cancellation;
embedded session disposal cancels and waits for its export to release its snapshot.

SqlCopyToTests (language and engine), SqlCopyToWireTests (InMemory/TCP) and SqlCopyProtocolTests
form the conformance corpus: all scalar types through SELECT CAST plus independent PostgreSQL
formatting, options, refusals, negotiation, bounded production, early exits and recorded overlap.

## Savepoint execution conformance (#1726, XT-5)

The engine SavepointMatrixTests and client SavepointFailureWireTests extend the named-control
corpus across in-process, InMemory and TCP execution. They check failed-control policy,
incomplete-undo recovery with exact commits, live crash images, and disposal/pool return while
undo is admitted. Nested-name and statement-failure rules below are unchanged.

## Named savepoints (#1726, XT-4)

SQL accepts SAVEPOINT name, RELEASE [SAVEPOINT] name and ROLLBACK [WORK | TRANSACTION]
TO [SAVEPOINT] name. The core forms are ISO SQL; optional SAVEPOINT follows the existing
PostgreSQL spelling family. Names use SQL identifier spelling: unquoted names fold to lowercase,
quoted names preserve case and doubled quotes decode to one quote. Canonical rendering quotes
the normalized name. These commands add three profile clauses (SAVEPOINT, RELEASE SAVEPOINT,
ROLLBACK TO SAVEPOINT). SET TRANSACTION inside an active scope is CS04074. Releasing the last
scope permits otherwise-early SET again; ROLLBACK TO retains its scope and the refusal. Ordinary
SQL statement failures remain statement-atomic and keep earlier work usable. Storage corruption
and I/O failures, including named-control parameter reads and result preparation, abort the explicit transaction
under #1364; incomplete partial undo instead retains the recoverable CK04009 fence. Named
CK04009 diagnostics retain the statement span. A closed database with a live fence returns
CS04005 over SQL and keeps the connection open.

Duplicate names are allowed; the newest matching scope wins. RELEASE discards the named scope
and every newer scope, retaining their effects. ROLLBACK TO undoes rows, index entries and scoped
locks after its target, discards newer scopes and keeps the target for repeated rollback. The
root transaction stays open and can continue work and commit. Commands require an explicit
transaction (CK04012); an unknown name is CK04013. Successful controls return affected count zero.
Pre-canceled controls change nothing; admitted undo completes despite later cancellation.
Incomplete undo reports Faulted transaction status and CK04009 for all work except rollback to
the same or an outer retained scope, or whole ROLLBACK. Pool return rolls back and clears names.
Failed named controls use the statement error translator; incomplete undo reports CK04009 with
the translated cause and Ready E on the open connection. Offline, disposed and corruption errors
keep precedence; corruption aborts the transaction.

PostgreSQL nested-scope behavior follows the locally rechecked
src/backend/access/transam/xact.c:4426-4498,4511-4607,4620-4733. Markers remain in memory and use
the existing durable row/index operations in storage format 7. SavepointConformanceTests,
NamedSavepointTests and NamedSavepointWireTests are the parser, in-process and InMemory/TCP
conformance corpora. The named tests include injected undo failure, lock-wait wakeup and
counter-driven non-parallel races against root rollback/disposal; adapter tests cover copied
live crash images with and without the enclosing commit.

## Full-text search

```sql
CREATE INDEX [IF NOT EXISTS] name ON t USING FULLTEXT (col [, col ...])
    [WITH (config = 'english')]

SELECT id, ts_rank(to_tsvector(body), plainto_tsquery('red fox')) AS score
FROM articles
WHERE to_tsvector(body) @@ plainto_tsquery('red fox')
ORDER BY score DESC LIMIT 10
```

This access method is specific to this engine. FULLTEXT and config remain valid
identifiers. Each of 1–32 distinct keys must be a character-string column
(CS05103 for a wrong type or too many columns). Array, JSONB and enum
columns fail this check even when their elements or labels are text.
PostgreSQL 16.15 has no FULLTEXT access method (42704). UNIQUE, expressions, ASC,
DESC, NULLS FIRST/LAST, INCLUDE, WHERE and unrecognized or nonliteral options
are syntax errors (CS00003). Both index and function configurations accept
`simple` and `english` without accent folding. The default is fixed at
`english`, matching pg_catalog.english on the PostgreSQL 16.15 reference
server. There is no session setting. An unknown name reports CS05101 and a
nonconstant function configuration reports CS05102. A build whose entries exceed
the memory budget uses temporary files, as a [spatial index](#spatial-indexes) does.

Compiled schema v14 records the full-text method, ordered columns and analyzer.
`COHESION_SCHEMA.INDEXES` reports one row per key with DIRECTION
`FULLTEXT (english)` or `FULLTEXT (simple)` and NULL in NULL_PLACEMENT.
DROP INDEX and DROP TABLE retire the owner. TRUNCATE leaves
an empty index. RENAME COLUMN updates names. DROP COLUMN requires dropping
a dependent index first (CS03056). A type rewrite rebuilds postings and
rejects a change to a non-character key (CS05103) after ordinary conversion checks. Script ownership applies
to indexes (CS03066). A catalog record exceeding 8,076 encoded bytes reports CS05042.
An unavailable stored analyzer version prevents open (CS06062).

### Expressions

`tsvector` and `tsquery` live in expressions. SELECT and the wire return
their PostgreSQL text representation, including escaped quotes, positions,
weights and operator parentheses. `tsvector 'cat:1A'`, `'cat'::tsquery` and
`CAST(x AS tsvector)` parse input syntax directly, with no text analysis.
Column, domain, array element, function argument and result declarations
refuse these types (CS05100). Casts and typed literals can appear inside
a SQL function body. Defaults, generation expressions, CHECK constraints
and index predicates reject search casts and typed literals (CS05100).
There is no new stored type. Invalid operand combinations report CS01006.
All these functions and operators propagate SQL NULL.

| Expression | Result |
| --- | --- |
| `to_tsvector([config,] text)` | Analyzed, sorted lexemes with positions |
| `to_tsquery([config,] text)` | Analyzed query with &amp;, &#124;, !, grouping, phrase distances, prefix * and weight restrictions |
| `plainto_tsquery([config,] text)` | Conjunction of surviving terms |
| `phraseto_tsquery([config,] text)` | Phrase preserving gaps for removed words |
| `websearch_to_tsquery([config,] text)` | Web syntax with double-quoted phrases, OR and minus exclusion |
| `vector @@ query`, `query @@ vector` | Boolean match. `text @@ query` analyzes the text with the default configuration |
| `q && r`, `q \|\| r`, `!!q`, `q <-> r` | Query conjunction, disjunction, negation and one-position phrase |
| `ts_rank([weights,] vector, query [, normalization])` | Single-precision relevance |
| `ts_rank_cd([weights,] vector, query [, normalization])` | Single-precision cover density |

The spelling `&&` has two meanings. Two arrays produce a Boolean
[overlap test](#one-dimensional-arrays). Two queries produce a query.
An array and a query in either order have no matching operator (PostgreSQL
16.15 SQLSTATE 42883). A search operand selects the search diagnostic
CS01006. Array operand and element mismatches retain CS02055.
`||` combines queries by OR and uses the ordinary concatenation rules
for arrays and text. With two JSONB operands Cohesion concatenates their
canonical text, so `JSONB '[1]' || JSONB '[2]'` yields the text `[1][2]`.
PostgreSQL 16.15 returns the JSONB array `[1, 2]`.

Write `a <@ @p` or `a<@@p` for inverse containment with a parameter.
In `a<@p` the parameter stays whole and the operator is `<`. In `v@@q`
the operator is `@@`. The phrase operator `<->` requires adjacent punctuation.
`!!` negates a query. A leading minus is an arithmetic sign.

| Input | PostgreSQL 16.15 | Cohesion |
| --- | --- | --- |
| `to_tsvector(ARRAY['cat','dog'])` | 42883 | CS01006. Use `array_to_string` first. |
| `to_tsvector(array_to_string(ARRAY['cat','dog'],' '))` | `'cat':1 'dog':2` | Same vector |
| `to_tsvector` on JSON or JSONB | Analyzes string values | CS01006. These overloads are unavailable. Extract text with `->>` first. |
| Enum as the text to analyze, including `state @@ query` | 42883 unless converted to text | Analyze the label. See [Enum arguments and results](#enum-arguments-and-results) for configuration and index restrictions. |
| Vector or query in `ARRAY[...]`, `ARRAY(SELECT ...)` or `array_agg` | Typed array | CS05100 |
| Vector or query in JSON constructors, JSON aggregates, `to_json` or `to_jsonb` | JSON string for a present search value | CS05100 |

The collection restrictions also apply to typed NULLs and empty aggregate
inputs. Cast to TEXT explicitly to collect the display spelling. Match
results and ranks have ordinary BOOLEAN and REAL types.

Use a REAL array in D, C, B, A order (defaults 0.1, 0.2, 0.4, 1).
Normalization is a bit mask. Bits 1 and 2 account for logarithmic and
linear document length, 4 for harmonic extent distance (cover density),
8 and 16 for unique lexemes and their logarithm, 32 for rank/(rank+1).
The replay tolerance for either score is 0.000001 absolute. An empty query
matches nothing. CS05104 means malformed input, CS05105 invalid distance or
weight, CS05108 a short weight array and CS05109 a NULL entry.

### Tokenization and limits

The shared analyzers split words on punctuation. PostgreSQL has additional
token classes for compounds, mail, numbers, hosts, markup and paths. Six
English differences were observed in a separate 16-input probe. These are
examples. Other inputs may also differ.

| Input | PostgreSQL 16.15 | Here |
| --- | --- | --- |
| state-of-the-art | 'art':5 'state':2 'state-of-the-art':1 | 'art':4 'state':1 |
| cat-dog | 'cat':2 'cat-dog':1 'dog':3 | 'cat':1 'dog':2 |
| co-operate | 'co':2 'co-oper':1 'oper':3 | 'co':1 'oper':2 |
| e-mail | 'e':2 'e-mail':1 'mail':3 | 'e':1 'mail':2 |
| cats@example.com | 'cats@example.com':1 | 'cat':1 'com':3 'exampl':2 |
| 3.14 | '3.14':1 | '14':2 '3':1 |

There is no separate raw row text limit beyond SQL storage. Each column
is analyzed independently. Analysis skips raw tokens of 2,047 UTF-8 bytes
or more. English bypasses stemming above 1,000 raw bytes and for ASCII
digit-bearing tokens. Indexed lexemes may occupy at most 1,024 UTF-8 bytes
(CS05110 on build or write). A vector payload fits 1,048,575 bytes, positions
saturate at 16,383 and each lexeme retains 255 analyzed positions or
256 explicit positions. The posting format admits up to 355,626 distinct
terms per vector and 520 payload bytes per term. The vector limits keep
analysis within both bounds. Input
vector and query terms fit 2,046 bytes. A query operand must start below
byte 1,048,575 including preceding terminators (CS05106 for size limits).
Phrase distances range from 0 through 16,384. Query nesting stops at 4,096
(CS05107). Statement memory exhaustion reports CS05067.

### Index selection

For a single stored table, an AND conjunct can probe postings when its
vector is to_tsvector of exactly one indexed column with the same configuration
and the query is independent of the row (including parameterized constructors).
Either match order works. Each key has its own position space. Concatenated
columns, mismatched configurations, row-dependent queries and matches under
SQL OR or NOT use ordinary expression evaluation. A query without a positive
anchor or a prefix exceeding 128 populated terms or 1,024 visits falls back
to a scan. The engine checks the complete predicate on fetched visible rows.

EXPLAIN shows FullTextIndexScan or FullTextTopK and the index name.
The latter needs a single-key index, the match as the entire predicate,
one descending ORDER BY on two-argument ts_rank or ts_rank_cd with the
same vector and structurally matching query (including a projected alias),
and LIMIT fitting a positive signed 32-bit count. DISTINCT, OFFSET,
subqueries, volatile projections, grouping, windows and joins preclude
this optimization. Other orderings, weights and normalization use ordinary
sorting. A bounded search that cannot finish never returns a partial page.
Specify a secondary key for deterministic ordering of equal scores.

## Clustered tables

```sql
CREATE TABLE customers (id BIGINT PRIMARY KEY CLUSTERED, name VARCHAR(100));
CREATE UNIQUE NONCLUSTERED INDEX by_name ON customers (name);
CREATE CLUSTERED INDEX by_time ON orders (created_at DESC NULLS LAST);
```

A column or table constraint in CREATE TABLE or ALTER TABLE ADD accepts CLUSTERED or
NONCLUSTERED directly after PRIMARY KEY or UNIQUE. CREATE [UNIQUE] accepts the word
immediately before INDEX. A new index defaults to nonclustered, including a primary key.
Both words remain available as identifiers. Rendering preserves the explicit choice
and leaves an omitted modifier absent. Neither contextual word adds a reserved token
or a separate clause to the language profile.

| Declaration | Result |
| --- | --- |
| CLUSTERED | Rows occupy this index's leaves. A table can have one such index (CS03098). |
| NONCLUSTERED | The index refers to the row. |
| CLUSTERED with INCLUDE, WHERE or USING | CS00003 at the incompatible clause. |
| Add, replace or drop clustering | Copy live rows into new storage and rebuild the other indexes. |
| Full-text or spatial index beside a clustered index | Allowed in either declaration order. |

## Replacing an index

```sql
CREATE [UNIQUE] [CLUSTERED | NONCLUSTERED] INDEX name ON t (key [, ...])
    [INCLUDE (column [, ...])] [WHERE predicate] WITH (DROP_EXISTING = ON | OFF)
```

The option follows the predicate. It adds one measured clause, CREATE INDEX DROP_EXISTING.
The renderer preserves both explicit values and omits an absent option. IF NOT EXISTS and
USING FULLTEXT or SPATIAL exclude this option, even with OFF (CS00003).

OFF requests ordinary creation. ON requires an existing index of this name on the table
(CS01052) and permission to drop and create it. The replacement keeps its name, owner and
position. The old definition remains in force until the new one is ready. Repeating the same
definition rebuilds storage. An existing clustered index requires an explicit CLUSTERED or
NONCLUSTERED. Replacing any other index defaults to NONCLUSTERED.

A primary key requires UNIQUE, its columns in the same order with the same effective key
directions and NULL placement, and no INCLUDE or WHERE. It remains a primary key. A unique
key referenced by a foreign key must stay unconditional and unique on the same columns.
Other B-tree definitions can change their keys, uniqueness, predicate and included columns.

## Per-column index order (#1631, SQ-K1; #1787, SQ-K4)

CREATE [UNIQUE] INDEX accepts column [ASC | DESC] [NULLS { FIRST | LAST }] on each key,
including partial indexes. Omitted order is ASC NULLS FIRST; DESC defaults to NULLS LAST,
matching ORDER BY (#1787, SQ-K4). This deliberately differs from PostgreSQL
src/backend/commands/indexcmds.c:2263-2270, which defaults to the opposite NULL placement.
Canonical SQL omits ASC, ASC's NULLS FIRST and DESC's NULLS LAST. PRIMARY KEY and UNIQUE
constraint column lists reject these options with CS00003. Index expressions remain excluded. The profile adds CREATE INDEX KEY ORDER (+1 declared clause).

Format 36 introduced ASC NULLS FIRST as the default key order (#1787). Current
catalog/record-space format 57 stores each key's effective order in B-tree index extension 4.
Compiled schema v14 carries `KeyOrders` for B-tree indexes. The language, catalog
and compiled enums use zero for ASC NULLS FIRST. An omitted or zero-filled
B-tree vector has that default. PRIMARY KEY and UNIQUE constraints use it too.
Earlier database and compiled schema formats are refused before any write.
`COHESION_SCHEMA.INDEXES` reports DESC in DIRECTION for descending keys.
NULL_PLACEMENT is LAST only for ascending NULLS LAST and FIRST only for descending
NULLS FIRST. Both columns use NULL for their defaults.

Each index component has its declared direction and independent NULL placement. A condition
can select several ranges in one index. Comparisons, BETWEEN (including SYMMETRIC), IN,
quantified comparisons, NULL, DISTINCT FROM and Boolean tests can supply bounds. AND, OR,
NOT and Boolean tests combine the keys according to SQL's three truth values. LIKE can use
the literal prefix under the index collation. ILIKE needs a case-insensitive collation.
An independent scalar or set subquery can supply its values when the table opens.
The full predicate filters the rows read. A partial unique index permits repeated NULL
keys. An unconditional unique index rejects duplicate keys even when they contain NULL.
SQL keys canonicalize signed zeros and place NaN below negative infinity. Stored values
keep their IEEE representation.

A stored table can supply ORDER BY from a matching index, including its clustering key.
A flat join preserves the order of the table it reads first. Equal columns of one type and
collation in WHERE or an inner join can stand for each other. Fixed columns can appear
anywhere or be omitted. Equality to a constant, parameter or independent scalar subquery
and IS NULL can fix a column. A non-NULL unique key determines the other columns of its
table. With an index on (a, b), `a IN (5, 6)` supports ORDER BY a, b. ORDER BY b alone
requires a sort. The requested keys must be contiguous and match the resolved collations,
directions and NULL placement. Reversing every direction and every NULL placement together
permits a backward scan. Partial reversal, computed keys, skipped varying columns and
incompatible collations require sorting. Pass-through aliases and ordinals can match.
A partial index requires proof that the query implies its predicate. ORDER BY defaults to
ASC NULLS FIRST and DESC NULLS LAST. NULL placement is immaterial for fixed keys or keys
proven non-NULL by NOT NULL (including primary keys), mandatory local NULL-rejecting conjuncts
or a proven partial-index predicate. Strict comparisons (parameters included), IN, BETWEEN,
LIKE and IS NOT NULL can supply that proof. OR, NOT and outer-join NULL extension cannot.
Equal ordering keys have unspecified tie order. A unique final key makes pagination deterministic.

The cost comparison accounts for the avoided sort and random base-row fetches. For a large
ordered scan the planner can choose to read and sort the table. Both directions retain the
statement's MVCC snapshot and full WHERE check. A plain LIMIT/OFFSET stops after enough
qualifying entries. Full-row DISTINCT over direct columns can count consecutive distinct
rows and stop when it fills the page. DISTINCT ON over a matching ordered scan stops after
enough distinct groups to satisfy OFFSET and LIMIT. Subqueries outside the ordering keys
can use this order, including correlated subqueries. Windows and recursive queries have
separate ordering rules. Raw-text JSON requires a sort. A matching JSONB index supplies
structural ordering. EXPLAIN reports `OrderedIndexScan` for a heap-fetching ordered read and
`IndexOnlyScan` for a covered ordered read. Both report direction=forward/backward and
use sort_removed=true when the read supplies ORDER BY. Partial indexes include an
implication proof. InMemory and TCP carry the same results and plans.


For an ordered page the optimizer can try the index and then switch to the complete
plan when too few rows or groups qualify. The statement keeps the same snapshot and
returns only the successful page. An ordered DISTINCT that needs a set can restart
with a sort if the set exceeds the grant. EXPLAIN can show estimated page misses in
`pages=` and the initial work limit in `try_rows=`. EXPLAIN ANALYZE shows how many
driver rows the try read and whether it restarted for rows or memory.

## Included columns

`CREATE [UNIQUE] INDEX [IF NOT EXISTS] ix ON t (k) INCLUDE (a, b) [WHERE predicate]`
stores the values of `a` and `b` in declaration order on each qualifying leaf entry.
Key comparison, ordering and uniqueness use only the declared keys. Partial predicates
determine which rows have entries.
SQL record-space format 57 persists the names of included columns.
Compiled-schema v14 records key and included columns in separate ordered lists.

| Condition | Result |
|---|---|
| An included name resolves to a stored column, including a nullable or variable-width column | All supported stored types and column collations are eligible. |
| An included name repeats a key or another included column, ignoring case | CS03086. PostgreSQL permits repetition. |
| An INCLUDE index has more than 32 key and included columns combined | CS03086. |
| An included column does not exist | CS01015. |
| IF NOT EXISTS names an existing index | The engine validates the INCLUDE list before skipping creation. The existing definition persists. |
| INCLUDE supplies an empty list, an expression, a collation, an operator class, an ordering option or a NULL placement | CS00003. |
| A PRIMARY KEY or UNIQUE constraint uses INCLUDE | CS00003. Use CREATE UNIQUE INDEX to declare included columns. |
| The named INCLUDE values of a qualifying row exceed 1,024 encoded bytes | The write or index build fails with CS05042. |

`COHESION_SCHEMA.INDEXES` lists the keys first.
Included rows follow with consecutive `ORDINAL_POSITION`, `DIRECTION = 'INCLUDE'` and
NULL `NULL_PLACEMENT`. Constraint key listings expose only enforcement keys.

PostgreSQL also counts the combined list, stores non-key values on leaves and restricts
the list to column names. [PostgreSQL 18 CREATE INDEX](https://www.postgresql.org/docs/18/sql-createindex.html)
and [indexcmds.c, lines 639–664](https://github.com/postgres/postgres/blob/3d6a828938a5fa0444275d3d2f67b64ec3199eb7/src/backend/commands/indexcmds.c#L639-L664).

### Reading a covered index

Each reference to a current stored table may read one index alone when it supplies every
column that the statement needs. This applies to joins, groups, windows, functions, casts,
subqueries, WITH, set operations and the sources of writes. A locking read or write target
fetches the physical record. A partial index requires proof that the query filter implies
its predicate. The full condition still applies. The physical tree must match the bound
definition. A key, payload or predicate input with a stored missing-value literal disqualifies
the index.

Reversible keys include BOOLEAN, signed integers, NUMERIC with a declared scale, binary
strings, enums, DATE, TIME, INTERVAL and UUID. TEXT/VARCHAR, CHAR and JSON qualify with binary
collation. A fixed-width CHAR value regains its trailing spaces up to the declared length.
A timestamp, timestamp with time zone, floating-point number or unscaled NUMERIC can also
supply a comparison, ordering, grouping, partition or COUNT operand. The key preserves
the comparison result even when it loses the original representation.

An index with INCLUDE stores the original values of lossy keys after the named columns.
These include folded strings, structural JSONB keys and arrays. CS03086 prohibits naming
a key again. The 1,024-byte limit applies to the named columns. If the additional originals
cannot fit in the leaf, an entry that needs them obtains them from its record.

For example, `CREATE INDEX ix ON orders (order_id) INCLUDE (status)` can supply
`SELECT status FROM orders WHERE order_id = 17` when `order_id` is INTEGER.
An index with key columns alone can also cover a projection. ORDER BY uses an index's order
under the usual matching rules and retains a sort otherwise. An ordering with ties has the
ordinary SQL tie-order semantics. The supported transaction isolation levels select the same
versions as a heap read. SERIALIZABLE remains unsupported. A
[locking SELECT](#select-locking-clauses) also needs the physical row identity
and checks the current version after acquiring the lock.

EXPLAIN reports `IndexOnlyScan` only for a proven heap-free access. Its EXPLAIN ANALYZE
detail includes `index_entries_read` before residual filtering and `base_rows_fetched=0`.
A covered candidate executed with a heap fetch reports `IndexScanWithHeapFetch` and both
counters. Ordinary heap-fetching lookups keep their existing operators, even when they find no rows.

## Partial indexes (#1630, SQ-P1/SQ-P2)

CREATE [UNIQUE] INDEX [IF NOT EXISTS] name ON table (column [, ...]) WHERE predicate
indexes exactly rows where the predicate is TRUE. FALSE and UNKNOWN are excluded. Predicates
must be immutable Boolean row expressions: columns, literals, built-in casts and immutable scalar
functions are supported. Reachable application casts have no volatility declaration and are refused;
unrelated registered casts do not prevent creation. Domain checks must be immutable. Parameters,
subqueries, aggregates, windows, sequences and stable or
volatile calls fail CS05091. Unknown columns retain CS01015; non-Boolean results retain
CS02003. Function overloads and column dependencies are persisted with canonical text.
Every reachable runtime conversion must be provably immutable. Columns, literals and declared
function results bound the possible types; CASE, COALESCE and NULLIF include every alternative,
even untaken ones. Unknown type sets check every conversion slot. A predicate that
fails to bind at reopen excludes the index from plans. Writes that maintain the
index fail even on empty input. TRUNCATE replaces storage without testing the
predicate. DROP INDEX removes the write restriction.
JSON/JSONB alternatives include their TEXT/BYTEA runtime conversion slots, including domains over
these types. A statically JSON/JSONB operand also checks its SQL slot. Domain parameters and function
results must retain immutable checks; function/domain DDL preserves unresolved write refusal.

A partial UNIQUE index enforces only matching non-NULL keys; any NULL key component permits
duplicates. It cannot enforce a primary key or serve as a foreign-key target. Ordinary unique
indexes keep their existing NULL semantics. UPDATE, UPDATE FROM, ON CONFLICT DO UPDATE, MERGE,
referential actions, DELETE/USING, TRUNCATE, rewrites and identity backfill maintain the subset.
Dropping a predicate/key column through SQL drops its partial index. `ALTER TABLE ... ALTER
COLUMN ... TYPE` on a predicate column fails with CS03083, including widening. To make that
change through SQL, drop and recreate the index around it.
RENAME preserves the expression.

**Conservative implication.** Mandatory AND conjuncts on both sides are matched after binding
column names, aliases, parentheses, literal signs and standard literal casts. Identical immutable
row expressions prove themselves, except expressions involving OR or NOT. Simple comparisons
of the same column and constant type, with the same resolved collation, use equality and ordered
bounds: x>10 implies x>5; x=7 implies x>=7; x>=7 does not imply x>7. A strict column/constant
comparison with a non-NULL constant implies that column IS NOT NULL. A Boolean column and its
= TRUE form are interchangeable. Floating-point bound deductions, parameter-dependent proofs,
contradiction reasoning, cross-column/transitive facts, OR and NOT reasoning decline optimization.
No unproven implication is used. The complete query predicate remains a residual filter.
Identical-expression matching preserves constant representations, including decimal scale, floating
sign bits and timestamp offsets; comparison bounds still compare values. Parameter-derived values
cannot supply proofs even after immutable function folding, nested calls, casts or literal signs.

Proofs use only the indexed input's own WHERE conjuncts and INNER JOIN ON conjuncts referencing
that input alone. ON terms must reference at least one of its columns; constant-only ON terms
can belong to another preserved subtree and supply no proof. Nullable outer-join inputs and
predicates from another scope supply no proof.
Proven partial indexes can provide equality seeks, ranges, correlated join probes and unbounded
subset scans, including UPDATE FROM targets, DELETE USING and MERGE inputs when their row
preservation permits it. Referential lookups can use a partial index when the lookup's own key
comparisons prove the predicate; the current reusable lookup proof recognizes IS NOT NULL on
compared key columns. Partial uniqueness never proves unconditional DISTINCT or join uniqueness.
EXPLAIN names the selected partial index and reports partial_predicate and implied_by conjuncts;
ConflictArbiter children describe inferred partial unique arbiters.
Unused partial indexes preserve ordinary join access paths. Floating zero comparisons retain both
signed zeros after conversion from integer or decimal comparands.

ON CONFLICT (columns) WHERE predicate infers matching unique column-set indexes whose predicates
that target WHERE proves. Unconditional unique indexes can also be inferred with a target WHERE.
Without a target WHERE, partial unique indexes are not inferred; ON CONSTRAINT never names one
(CS03035). The inference WHERE is distinct from DO UPDATE WHERE and does not filter proposed rows:
each arbiter uses the proposal's actual predicate membership. Non-row-local target predicates (subqueries, aggregates, windows and sequences) refuse CS05092.
After that locality check, target WHERE uses ordinary function validation: unknown functions fail
CS01016 and scalar aggregate modifiers fail CS05032 before any row is written.
Parameters and non-immutable calls are accepted but supply no proof of a partial predicate. Other valid
forms with unproven implication fail partial inference with CS03035. Untargeted
DO NOTHING checks every unique index, including applicable partial indexes, and skips conflicting
proposals. Applicability uses the proposed row's predicate result, without query implication.
Each proposed row's CHECKs run first. Arbiters are visited in index creation order (a table-declared
primary key first), stopping at the first conflict. A later partial predicate's evaluation error
is raised only when arbitration reaches it. Up-front sorted key locking retains this error order;
an errored predicate contributes no key lock.
Preparation retains failure markers; reaching one re-evaluates its immutable predicate to raise
the error without retaining an exception for each failed proposal.
NULL-containing partial keys neither conflict nor take uniqueness locks, including on deletion.

`COHESION_SCHEMA.INDEXES` exposes the canonical predicate in the nullable PREDICATE column.
Views over this relation retain that text. Partial unique indexes are excluded from
TABLE_CONSTRAINTS because their uniqueness is conditional.
Current SQL record-space format is 57 and compiled-schema format is v14; earlier files and
artifacts are refused with the existing coded format gates and no upgrade reader.


## Foreign-key constraint timing

Column references and table foreign keys accept the same timing clause in CREATE TABLE and ALTER TABLE ADD.

```sql
[CONSTRAINT name] REFERENCES parent (columns) [referential_actions] [constraint_timing]
[CONSTRAINT name] FOREIGN KEY (columns) REFERENCES parent (columns) [referential_actions] [constraint_timing]
constraint_timing ::= [NOT] DEFERRABLE [INITIALLY { IMMEDIATE | DEFERRED }] | INITIALLY IMMEDIATE
SET CONSTRAINTS { ALL | [schema.]name [, ...] } { DEFERRED | IMMEDIATE }
```

Foreign keys default to NOT DEFERRABLE and INITIALLY IMMEDIATE. Canonical SQL emits both timing attributes
for a deferrable foreign key. DEFERRABLE, INITIALLY, DEFERRED, IMMEDIATE and CONSTRAINTS remain contextual.
The following table shows checks and actions while a foreign key is deferred. Each action applies independently
to ON DELETE and ON UPDATE. A child key containing NULL needs no check under MATCH SIMPLE.

| Referential action | Child insert | Child key update | Parent delete | Parent key update |
|---|---|---|---|---|
| NO ACTION | Queue existence check | Queue existence check | Queue old key check | Queue old key check |
| RESTRICT | Queue existence check | Queue existence check | Check at statement | Check at statement |
| CASCADE | Queue existence check | Queue existence check | Delete children at statement | Update children at statement |
| SET NULL | Queue existence check | Queue existence check | Set child keys at statement | Set child keys at statement |
| SET DEFAULT | Queue existence check | Queue existence check | Set defaults and recheck the removed key at the statement | Set defaults and recheck the old key at the statement |

A referential action that writes a new child key follows the same child-side rule. Checks evaluate surviving
references, including parent reinsertion and child deletion or re-keying before validation. In immediate mode
the usual statement checks and referential action order apply. An autocommit statement validates before
publishing its changes. A foreign key added to existing data validates immediately. TRUNCATE uses its table-set
dependency rules and COPY TO reads rows.

SET CONSTRAINTS ALL changes every deferrable foreign key. A schema-qualified name selects every matching
constraint in that schema. Unqualified names resolve in dbo. The catalog compares names case-insensitively, including quoted names. A missing name reports
CS01052 (42704). A named nondeferrable constraint accepts IMMEDIATE and refuses DEFERRED with CS03406 (42809).
SET CONSTRAINTS outside a block accepts a valid selection with warning CS04076 and has no lasting effect.
IMMEDIATE first checks all pending keys in its selection. Failure reports CS03039 (23503) with the constraint name
and preserves the previous modes and pending checks. The transaction can continue after the statement failure.
PostgreSQL requires rollback of its failed block or subtransaction before another write.
ROLLBACK TO restores both as of the marker, including
checks consumed by a successful IMMEDIATE. RELEASE preserves the current modes and checks.

COMMIT and SET CONSTRAINTS IMMEDIATE lock each matching parent row through transaction end.
Validation waits for a writer deleting or updating that row. An uncommitted parent insert in
another transaction cannot satisfy the check. Transactions referencing disjoint parent rows
can validate concurrently.

Under REPEATABLE READ, and for a single statement, the parent must be live and the
transaction's snapshot must have seen a parent with the key. Another transaction's committed
update of the parent's other columns keeps the reference, as in PostgreSQL. A parent that other
transactions deleted and inserted again with the same key also keeps it; PostgreSQL reports
40001 (serialization failure) there. A deleted or re-keyed parent, and a parent first inserted
after the snapshot, fail with CS03039. READ COMMITTED accepts any live parent.

An unsatisfied check at COMMIT reports CS03039 with the constraint name and rolls back the transaction.
The session accepts a new statement on the same connection. The existing error and ready frames carry the outcome.

INITIALLY DEFERRED requires explicit DEFERRABLE (CS00003). PostgreSQL also accepts bare INITIALLY DEFERRED.
CHECK and NOT NULL cannot be declared DEFERRABLE. The column forms report CS00003 (42601) and a table CHECK
reports CK00001 (0A000), matching the recorded PostgreSQL 16 diagnostics. Deferrable UNIQUE, PRIMARY KEY
and ALTER TABLE ALTER CONSTRAINT report CK00001. Schema declarations of deferrable foreign keys are not available yet.

PostgreSQL 16.15 sources cover the [parent action timing](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/commands/tablecmds.c#L12065-L12151),
[child existence checks](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/utils/adt/ri_triggers.c#L242-L275),
[commit checks](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/commands/trigger.c#L5241-L5268),
[rollback to a savepoint](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/commands/trigger.c#L5442-L5479)
and [SET CONSTRAINTS](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/commands/trigger.c#L5721-L5867).

## Foreign-key update actions (#1723, SQ-F1/SQ-F2)

Foreign keys accept ON UPDATE { CASCADE | SET NULL | SET DEFAULT | RESTRICT | NO ACTION }
in CREATE TABLE column REFERENCES/table constraints and ALTER TABLE ADD CONSTRAINT/ADD COLUMN.
ON DELETE and ON UPDATE can appear in either order, once each; omitted actions independently
mean NO ACTION. Canonical constraint SQL renders ON DELETE before ON UPDATE. Duplicate actions
and incomplete actions report CS00003. Action column lists remain CK00001.

Catalog format 57 and compiled-schema v14 retain both actions.
INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS reports DELETE_RULE and UPDATE_RULE.
The schema builder methods `OnDelete` and `OnUpdate` support all five actions
and default to NO ACTION.

UPDATE, UPDATE FROM, ON CONFLICT DO UPDATE and MERGE execute CASCADE, SET NULL and
SET DEFAULT through a bounded statement closure before applying any row. DELETE SET actions
also seed update actions when they change a referenced key. RESTRICT checks immediately;
NO ACTION checks the final state at the selected constraint time, including another parent supplying the old key.
Action eligibility compares stored binary key images, including case/accent changes under an
insensitive collation; an old key containing NULL matches no child (MATCH SIMPLE).

Actions match child keys after the statement's own assignments. A directly assigned key that
still matches the old parent receives the action; a key assigned elsewhere keeps that value.
A later proposal from the same parent row and constraint replaces that origin's earlier proposal.
Different action origins proposing different values for one column report CS05085, independent
of traversal order. The same number with other [digits](#digits-after-the-decimal-point) is no
conflict, and the column gets the digits of one of them. An unchanged cell adds no proposal;
conflicts compare completed values after
same-origin revisions converge. First-pass ON DELETE SET writes participate with their origins:
different DELETE/UPDATE replacements raise CS05085, while equal replacements converge. This mixed
action rule is explicit rather than depending on PostgreSQL trigger order.
RETURNING reports the statement's own row image before subsequent actions,
on every update path. Closure memory on every path, including plain DELETE, obeys the statement
budget (CS05067); abandoned lock-retry attempts release their retained buffers and reservations.

PostgreSQL references: src/backend/parser/gram.y:4581-4689 and
src/backend/utils/adt/ri_triggers.c:897-955,1223-1328,4237-4250. The cascade query matches
old foreign keys against the completed direct assignments; RETURNING precedes AFTER ROW actions.

## Window stage (#1526, SQ-W1/SQ-W2/SQ-W3)

OVER accepts inline PARTITION BY and ORDER BY (including direction and NULLS FIRST/LAST),
OVER name, and parenthesized copies of earlier named windows. WINDOW definitions appear
after HAVING and before the query tail. Names use the existing case-insensitive identifier
rules. A copied window cannot specify PARTITION BY; it can supply ORDER BY only if its base
has none. Definitions cannot reference themselves or later definitions. ROWS, RANGE and
GROUPS frames, exclusion, aggregate windows and FIRST_VALUE/LAST_VALUE/NTH_VALUE execute
as described below.

ROW_NUMBER, RANK, DENSE_RANK, PERCENT_RANK, CUME_DIST, NTILE and LAG/LEAD execute after
WHERE, grouping and HAVING, before DISTINCT, final ORDER BY and pagination. SELECT output
and ORDER BY are the only legal positions at each query level. Window arguments and keys
may contain grouped expressions, aggregates and GROUPING, but cannot contain windows.
RANK leaves peer gaps; DENSE_RANK does not. PERCENT_RANK is (rank-1)/(partition rows-1),
or zero for a singleton. CUME_DIST includes the last peer. Without window ORDER BY, all rows
are peers and navigation/ROW_NUMBER use an unspecified order. Ranking outputs are BIGINT,
distribution outputs DOUBLE PRECISION and NTILE outputs INTEGER. They retain the engine's NULL
placement (ascending NULLS FIRST, descending NULLS LAST) unless overridden, following
the existing engine rule. This differs from PostgreSQL's defaults.

NTILE evaluates its integer bucket argument once on the first row of each ordered partition;
NULL returns NULL and nonpositive counts report CS05078 (22014). Larger buckets precede
smaller ones. Counts larger than the partition leave trailing buckets empty. LAG/LEAD use
offset 1 and default NULL when omitted, respect NULL values, accept per-row signed integer
offsets (negative reverses direction), and return NULL for NULL offsets. Offset zero reads the
current row; an out-of-partition target uses that row's default. Value/default expressions use
the engine's common-type implicit-cast rules and registered casts; unknown text constants coerce to
the selected value type during binding, including unused defaults, with ordinary CAST diagnostics. Offsets and bucket counts accept the engine's signed integer types,
including BIGINT, with overflow-safe navigation through the full Int64 range.
NEXT VALUE FOR retains its existing CS03076 exclusion in window arguments and keys;
PostgreSQL-style nextval() keeps its ordinary per-call evaluation, except that windows with equal
specifications, or a sort that prefixes another's, evaluate a scalar key once (below), as PostgreSQL
does for equal specifications (parse_agg.c:1103-1112). Equal scalar keys in other windows, or in one window's PARTITION BY and ORDER BY, evaluate separately; PostgreSQL's target matching evaluates them once (parse_clause.c:2205-2206,2815-2826).
If the first NTILE argument is NULL, the entire partition returns NULL even when later
rows' bucket expressions differ. This follows the SQ-W1 contract; PostgreSQL can retry
initialization after a NULL argument (windowfuncs.c:424-440).

The WindowAgg stage groups equal partition/order specifications and processes longer orderings
before compatible prefixes so those groups share a sort. EXPLAIN names partition/order keys,
functions and sort_shared for each group. Window inputs, augmented result rows, sort indexes,
key payloads and partition scratch reserve the statement grant before retention; CS05079 refuses
an excess of window bytes, and CS05067 refuses when concurrently retained plain SELECT bytes fill the grant first. Every reservation unwinds on success, error or cancellation. Whole input and
output rows remain charged until the stage ends; scratch releases at each partition boundary.
Reference-identity ownership avoids duplicate payload charges; consumed input rows and
partition state release as described under SQ-W3 below. Eligible window stages can spill as described below (#1789). LIMIT cannot truncate the
input partitions. Window-free queries retain their existing plan and object layouts.

### Window partition spill (#1789)

With temporary space, an eligible window spools its completed input on the
existing grant refusal. Each sort group evaluates keys in input order, sorts by partition,
ordering and input ordinal, then computes one partition at a time. When a partition exceeds
the remaining grant, the frame evaluator reads sorted rows by position from temporary runs. Output sorts back by ordinal before the next group and final projection.
Compatible groups carry their saved keys; their functions still execute group by group.
Observed unordered order, peer ties, DISTINCT's first representative, LIMIT, volatile calls,
sequence values, expression errors and RecordsExamined retain the fitting path's behavior.
Eligible hash-aggregation output may feed a window. Unsupported grouped state retains its
existing refusal. CTAS and INSERT SELECT use the same source path.

| Window state | Capacity |
| --- | --- |
| Stage input/output run | Logical row chains share the outer statement's temp quota and use no client result slot |
| Sort arena | Remaining statement grant after active reader and fixed stage state, less 32,768 B construction allowance; record bound admits at least a two-way merge |
| Partition/frame buffer | Indexed temporary rows on a partition admission or frame scratch refusal; fixed reader and evaluator state share the grant |
| Stage input and sort handoff | At most 131,072 fixed bytes beyond the grant |
| Indexed partition evaluation | Row and index readers, aggregate caches and ordered frames share the grant. The live-heap guard allows 65,536 bytes beyond it |
| Deferred collation, unsupported key family or unencodable cell | Refusals follow the rule below; no approximate encoding or spilled-stage restart |
| Non-membership correlated/deferred frames | Existing ownership and refusal |
| DML source | In-memory window state and SELECT buffers share the statement grant |
| Statement reaching application or SQL-defined reference/pseudo-type parameters, application casts or checked application/SQL domains | Keeps the existing window owner because callbacks can observe reference identity. Binding includes nested calls, views, writes and unevaluated branches. Uncertain calls and conversions count as reachable. Unused registrations have no effect |
| Statement reaching a SQL-defined function taking only value-type parameters | Keeps batch 6 spill for explicit partitions that fit. Unpartitioned windows retain their original path and partitions needing indexed rows retain their refusal |

OVER () treats all input rows as peers and retains their encounter order. OVER (ORDER BY ...)
uses the same single partition and orders ties by input ordinal. Ordinary window memory refusals preserve the first
CS05079 (SQLSTATE 54000) or CS05067 (SQLSTATE 53200). Unsupported cells or key
families keep their codec failure in the exception data. Large rows use the shared
record chain. A single row that exceeds the grant reports CS05067 with its encoded
size and budget. Exhausting the statement quota after admitting a chain reports
CK05002. Neither case repeats an expression.

Fitting statements use the existing charges. A later refusal restarts only when no
restart-sensitive expression can be repeated, restoring its visit count; otherwise it keeps the
original refusal. If an ordinary memory/quota/floor fallback cannot finish, it preserves that
original memory code/message, with its temp cause retained as diagnostic exception data. The
recomputation of frames keeps its limit of 1,000,000 visits (CS05084). EXPLAIN ANALYZE includes
the stage's spilled bytes, runs and merge passes. Stage runs close on completion and every
failure or owner termination; consumed-run cleanup cannot replace the computed outcome. Startup
sweeping removes crash leftovers. No persistent or wire format changes.

Views render, compare and reload window expressions and named definitions through canonical SQL;
no disk or wire version changes. Reference semantics were re-derived from PostgreSQL
src/backend/parser/parse_clause.c:2766-2902, parser/parse_agg.c:879-994,
utils/adt/windowfuncs.c:139-154,264-285,334-369,416-482,534-575 and
optimizer/plan/planner.c:6252-6395. Tests compare generated data with independent computations;
no live PostgreSQL comparison is claimed.

| Code | Condition |
| --- | --- |
| CS00011 | Window argument count or call modifier |
| CS01064 | Duplicate WINDOW name |
| CS01065 | Unknown or forward window reference |
| CS01066 | Invalid copied PARTITION BY or ORDER BY |
| CS01067 | Invalid JSON access or IS JSON operand signature (42883) |
| CS02068 | Non-integer offset or bucket argument |
| CS02069 | Incompatible navigation value/default types |
| CS05076 | Invalid window placement or missing OVER |
| CS05077 | Nested windows |
| CS05078 | Nonpositive NTILE count (22014) |
| CS05079 | Statement window memory exceeded |

### Frame execution (#1526, SQ-W2)

ROWS accepts the short UNBOUNDED PRECEDING, n PRECEDING and CURRENT ROW forms, and
BETWEEN bounds using UNBOUNDED/n PRECEDING, CURRENT ROW and n/UNBOUNDED FOLLOWING.
The short form ends at CURRENT ROW. Boundary categories follow PostgreSQL: a start
category after its end, UNBOUNDED FOLLOWING starts and UNBOUNDED PRECEDING ends fail
with CS05080 (42P20). Two offsets in the same direction may describe an empty frame;
their numeric values are not a planning-time ordering restriction. Offsets accept signed
integer expressions and parameters, evaluated once per window execution and shared across
partitions; a named specification shares initialization across its functions. Empty input
does not initialize offsets. Current-query row variables, aggregate and window functions
are prohibited. GROUPING in a frame offset fails with CS05081 on plain GROUP BY,
ROLLUP, CUBE and GROUPING SETS. Outer-query values remain constant for each child-window execution.
Offsets use the engine's signed integer domain; numeric/text assignment coercions require
an explicit CAST. PostgreSQL uses assignment coercion at this boundary. Noninteger, NULL and
negative offsets report CS02070 (42804), CS02071 (22004) and CS02072 (22013).
Offsets beyond the partition, including Int64.MaxValue, clamp without arithmetic overflow.

Without an explicit frame, ORDER BY uses RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW,
including every current-row peer; without ORDER BY the frame is the whole partition.
Explicit offset-free RANGE also executes, including CURRENT ROW peer boundaries and
UNBOUNDED FOLLOWING. RANGE offsets, GROUPS, EXCLUDE and NULL treatment execute as
described under SQ-W3 below; FROM FIRST/LAST retain CK00001. Explicit frames do not change
ranking/navigation semantics. A named window with an explicit frame may be referenced
by OVER name, but cannot be copied by OVER(name) or another named definition (CS01066).

All catalog aggregates execute over frames, including FILTER, Boolean/statistical functions,
STRING_AGG, LISTAGG and application aggregates. DISTINCT inside an aggregate window is
CK00001. Existing engine aggregate-input ORDER BY and WITHIN GROUP execute as well;
this extends PostgreSQL, which refuses aggregate-local ORDER BY with OVER. FILTER runs
before input expressions. On grouped rows a window aggregate can take an aggregate
result as an argument, as in `SUM(SUM(v)) OVER w`. Its FILTER cannot use an aggregate
or GROUPING of the window's query level. Empty frames return COUNT zero and other
native aggregates NULL.
The result type, collation, coercions and numeric rounding are the ordinary aggregate's.
FIRST_VALUE, LAST_VALUE and NTH_VALUE default to RESPECT NULLS and read the selected frame member;
an empty frame or missing nth member returns NULL. NTH_VALUE's index is evaluated per
current row; NULL yields NULL and nonpositive values report CS05082 (22016), even for
an empty frame. NTH_VALUE accepts the engine's signed integer types, including BIGINT;
a noninteger index reports CS02073 (42804). Value types follow the first argument, including CHAR and its collation.

Native growing and moving frames use the incremental states described under SQ-W3.
Application and order-sensitive aggregates preserve their input order and use the existing
1,000,000 candidate-visit recomputation cap (CS05084), shared across statement stages.
Ordered aggregate inputs evaluate their arguments and keys once after FILTER, reserving
computed payloads and sort buffers before retention. String accumulators charge their
retained builder chunks as well as output values. Finished values are admitted while input,
sort and builder buffers still overlap. Reservations unwind on every exit.
No public accumulator contract, disk version or wire format changes.
EXPLAIN retains frame boundaries for each function and ANALYZE reports frame_visits,
counting candidate aggregate inputs before FILTER. Frames do not split shared sort groups,
and LIMIT applies after the complete window input. Generated tests enumerate every legal
boundary-category pair, NULL/tied keys, both directions, explicit NULL placement, empty and
singleton partitions, zero and oversize offsets, several windows, FILTER and value functions.
Work-counter tests establish linear growing-frame transitions against a brute-force reference.

References re-derived in the local PostgreSQL clone: parser/gram.y:16882-16933
(bound categories), parser/parse_clause.c:2885-2902,3697-3719 (copies and ROWS offset types),
executor/nodeWindowAgg.c:734-770,2233-2279 (incremental frames, NULL/negative offsets),
utils/adt/windowfuncs.c:656-723 (frame value functions). No live PostgreSQL comparison is claimed.

| Code | Condition |
| --- | --- |
| CS02070 | Noninteger ROWS frame offset (42804) |
| CS02071 | NULL frame offset (22004) |
| CS02072 | Negative frame offset (22013) |
| CS02073 | Noninteger NTH_VALUE index (42804) |
| CS05080 | Invalid frame boundary categories (42P20) |
| CS05081 | Row variable, aggregate or window in frame offset (42P20) |
| CS05082 | Nonpositive NTH_VALUE index (22016) |
| CS05083 | OVER on a scalar function (42809) |
| CS05084 | Statement window frame recomputation exceeds 1,000,000 input visits (54000) |


### RANGE, GROUPS, exclusion and moving state (#1526, SQ-W3)

RANGE offset frames require exactly one ORDER BY key. Integer keys accept signed integer
offsets; DECIMAL accepts integer/decimal offsets; REAL/DOUBLE accept numeric offsets.
DATE, TIME, TIMESTAMP, TIMESTAMPTZ and INTERVAL keys accept INTERVAL offsets. Other key
domains and incompatible offsets report CS02074 and CS02075. NULL offsets retain CS02071;
negative or NaN RANGE offsets report CS02076. Floating positive infinity is a valid offset.
Offsets initialize once per execution, including across partitions, and empty inputs do not
initialize them. GROUPS counts peer groups, accepts the ROWS integer-offset domain and
requires ORDER BY (CS05087). Offset RANGE ordering arity reports CS05086.

Distance boundaries follow ordering direction, including DESC, explicit NULL placement and
peer-inclusive zero offsets. A NULL current key's offset boundary is its NULL peer boundary;
non-NULL frames compare NULL candidates by sort placement. Exact numeric boundaries use
scaled integers without overflowing a key's storage type. Floating infinities follow PostgreSQL
in_range, including the indeterminate infinity +/- infinity case. SQL retains its established
NaN-low ordering, a documented departure from PostgreSQL's NaN-high ordering. Temporal offsets
use the engine's existing TimeSpan INTERVAL duration, with wall-clock TIMESTAMP and UTC
TIMESTAMPTZ identity. TIME distances never wrap at midnight. Calendar months and infinite
temporal values are outside the engine's scalar domain; RANGE adds neither. TIME uses the
whole duration because TimeSpan does not retain PostgreSQL's separate month/day/time fields.
Unrepresentable timestamp/date or interval boundaries retain CS02048 (22008) and CS02062 (22015), respectively.

EXCLUDE NO OTHERS is the default. EXCLUDE CURRENT ROW removes just the current row;
EXCLUDE GROUP removes all current ordering peers; EXCLUDE TIES keeps the current row if
it belongs to the frame and removes its other peers. These rules also apply to ROWS and to
windows without ORDER BY, where the whole partition is one peer group. Exclusion affects
aggregate/value functions; ranking and navigation remain frame-independent. Canonical SQL
omits explicit NO OTHERS, which is semantically identical to omission.

The local PostgreSQL grammar implements IGNORE/RESPECT NULLS, so these clauses execute for
LAG, LEAD, FIRST_VALUE, LAST_VALUE and NTH_VALUE. Omission means RESPECT NULLS; explicit
RESPECT is retained in canonical SQL. IGNORE skips NULL argument values when counting
navigation/frame members; offset zero still reads the current row. Incompatible functions
report CS05088. FROM FIRST/LAST has no implementation in the local PostgreSQL grammar and
retains its named CK00001 refusals. Value-function NULL skipping scans the selected members;
it does not promise the moving-aggregate complexity bound.

For floating SUM and AVG, ROWS, RANGE and GROUPS frames use the ordinary aggregate
accumulator in frame order, including when the partition spills. Identical frames reuse
the result. A fixed frame head lets the accumulator append new inputs. A moving head
starts a fresh reduction because subtracting a rounded term cannot recover the lost
digits. EXCLUDE CURRENT ROW, GROUP and TIES recompute each distinct frame over its
included intervals. With an aggregate-local ORDER BY, each distinct frame sorts
its included inputs before reducing them. The CS05084 recomputation cap applies.

Exact SUM and AVG, COUNT, Boolean and statistical functions use inverse transitions when their
arguments and FILTER contain neither volatile functions nor subqueries. Safe MIN/MAX inputs
use monotonic queues. A frame after exclusion is represented by at most three intervals,
whose endpoints advance monotonically. On the inverse and queue paths, each function evaluates FILTER once
per visited input and evaluates its argument only when FILTER admits that input. Cached
arguments, FILTER
outcomes and all interval states release at the partition boundary. Exact decimal SUM/AVG and
statistics retain scaled BigInteger sums (and squares for statistics), rounding only the result;
small decimal terms survive cancellation of large terms. Floating statistics use exact binary sums and squares
in units of 2^-1074, rounding the final quotient to DOUBLE; nonfinite inputs are tracked
separately so removing them restores finite results. The inverse and queue paths
ignore aggregate-local ordering.

Volatile inputs (including nextval, setval, a registered random function and application
functions unless marked Stable or Immutable) and subquery arguments/FILTER use the restart
path. When the frame head
moves, arguments and FILTER are evaluated again over the new frame, including correlated
subplans and prepared branch predicates on a previously visited row. The existing CS05084
recomputation cap applies. This follows PostgreSQL executor/nodeWindowAgg.c:3002-3033;
only invertible functions over safe expressions use inverse transitions and cached inputs.

EXPLAIN ANALYZE reports frame_visits (distinct evaluated native inputs; fallback candidate
visits), transitions, inverse_transitions and boundary_visits. RANGE boundaries use advancing
cursors; GROUPS uses a partition peer index. Safe native transition work is O(n), including
exclusion; MIN/MAX queue comparisons are amortized O(n). The existing 1,000,000-visit CS05084 cap remains
for application aggregates and order-sensitive recomputation, and application Finish stays
once-only. Application accumulator internals remain application-owned; the engine accounts
its fixed state handle, evaluated inputs and sort buffers without inspecting opaque user state.

Window ownership uses a reference-identity ledger with exact power-of-two entry/bucket array
charges, including simultaneous old/new arrays during growth. Aliased scalar, text, CHAR and
binary payloads are charged once. Augmented rows replace consumed input rows, and the input
list drops its capacity. Keys release before an incompatible sort; shared sorts retain their
keys. Partition peer indexes, argument caches, monotonic queues, exact transition limbs and
string-builder chunks reserve before retention and release at the partition boundary.
Correlated argument-result vectors and temporary rows release with their partition; nested
window outputs are immediately adopted by the enclosing owner when their inner stage completes.
DISTINCT scratch and final-collector keys share the same owner. Matching statement metrics
prevent an inherited execution context from charging an independent statement; native string
builder accounting is enabled only by the window executor.
Output cells remain charged until the stage ends. Reference-buffer capacity/growth and fixed
operator scratch use explicit bounded allowances; these are logical retained-memory charges,
not a claim that GC heap measurements equal the grant. The ownership ledger itself is charged.
Final ordered collectors remove discarded outputs and keys from the partition cleanup owner
before releasing their ledger charges, including bounded LIMIT heaps. Cleanup uses counted
reference-identity membership with bounded dictionary-capacity allowances and O(1) removal.
At startup the window owner admits statement subquery vectors and CTE/relation rows from
caches without a separate SELECT reservation. This includes all vectors and rows already in
those caches during recursive evaluation and relation copies held only by the joined-DML
ledger. Outside recursion, DML subquery vectors and relation copies keep any existing SELECT
reservation, as plain SELECT caches do (#1828). Failed admission reports CS05067. The window
owner charges each shared payload once.
Scalar, EXISTS and IN/quantified subquery caches share this admission path. Plain children
clear their owned source cells and buffers after copying the cached values, including unread
EXISTS rows, so completed async frames cannot keep discarded payloads alive across admission. Computed IN-list
inputs use normal expression evaluation and retention. An ARRAY subquery retains its completed array as one value.
Eligible window stages can spool partitions (#1789). Success, refusal and cancellation release the entire grant. Window-free
queries retain their existing layouts and allocation costs. No public accumulator contract,
compiled-schema/catalog version or wire format changed.

Independent membership tests cover every legal bound category and all exclusions in ROWS,
GROUPS and all twelve supported RANGE key types, both directions and NULL placements;
native aggregates are also compared with ordinary recomputation. InMemory/TCP, EXPLAIN,
persisted-view reload, budget boundaries and NativeAOT checks exercise the same behavior.
References re-derived from the local PostgreSQL source: parser/parse_clause.c:2913-2959,
parser/gram.y:16757-16761, utils/adt/float.c:1068-1135, int.c:652-731,
date.c:1065-1084,2215-2258, timestamp.c:3864-3979, numeric.c:2582-2687,
executor/nodeWindowAgg.c:734-770,3674-3697,3860-3935. No live PostgreSQL comparison is claimed.

| Code | Condition |
| --- | --- |
| CS02074 | Unsupported RANGE ordering-key domain (0A000) |
| CS02075 | Incompatible RANGE offset domain (0A000) |
| CS02076 | Negative or NaN RANGE offset (22013) |
| CS02077 | Bitwise operand outside SMALLINT/INTEGER/BIGINT (42804) |
| CS02078 | Invalid JSON access/assignment input, encoding, Unicode conversion or depth (22032) |
| CS02079 | JSON kind cannot convert to the requested numeric/Boolean type (22023) |
| CS02080 | Incompatible declared CASE, COALESCE, GREATEST or LEAST alternatives (42804/42846) |
| CS05086 | Offset RANGE requires exactly one ordering key (42P20) |
| CS05087 | GROUPS requires ORDER BY (42P20) |
| CS05088 | NULL treatment on an incompatible function (42601) |


Double-quoted identifiers use doubled `""` for an embedded double quote: `"a""b"` names
`a"b` in tables, columns, aliases and function names. Rendering escapes it the same way.
An escaped final quote without a closing delimiter is CS00003 (#1235).

The contract for the Cohesion SQL surface that executes today. **Supported** means
the documented subset has been measured through a live engine, including correct
results, state changes, or intended semantic errors. Recognized clauses without
execution support report `CK00001`; unknown commands report `CS00002`; text the
parser did not consume reports `CS00003`, so nothing executes a truncated statement
(see [Statement completeness](#statement-completeness-1068)). Extending
the profile requires updating the parser, this matrix, and the engine's
`SqlLanguageConformanceTests` execution-case table in the same change. That test
enumerates the profile and fails if any advertised clause lacks a passing case.
MERGE's advertised clause is measured through action execution and RETURNING.

## Transaction isolation (#1012)

`BEGIN [WORK|TRANSACTION] [ISOLATION LEVEL level [, ...]]`, `START TRANSACTION
[ISOLATION LEVEL level [, ...]]` and `SET TRANSACTION ISOLATION LEVEL level [, ...]`
execute through the existing request and Ready frames. READ COMMITTED maps to ReadCommitted,
REPEATABLE READ to Snapshot, and READ UNCOMMITTED to ReadCommitted. A state-valid control with
SERIALIZABLE anywhere in its mode list is refused with CS04073 (0A000). Commas are optional between complete modes;
repeated supported levels use the last mode. All mode words remain contextual identifiers.
The transaction modes READ ONLY, READ WRITE, DEFERRABLE and NOT DEFERRABLE report CK00001 naming the form.
Incomplete or malformed isolation modes report CS00012 (42601).

Outside a block, SET succeeds with Warning CS04071 (25000) and has no effect, including for
SERIALIZABLE. Inside a block, SET must precede its first admitted data statement (CS04072, 25001),
including SELECT, plain EXPLAIN and unsuccessful data/DDL attempts. Malformed or refused control
statements and pre-canceled requests do not consume that first statement. SET outside a block
returns its warning and nested BEGIN retains its state error before checking SERIALIZABLE; an
aborted transaction retains its existing refusal. Repeated early SET is allowed. Even an idempotent
SET after data is refused; PostgreSQL permits that exception, but the owner rule here does not.
The outside-block warning follows PostgreSQL src/backend/utils/misc/guc_funcs.c:83 and
src/backend/access/transam/xact.c:3763-3799. A failed SET leaves the transaction usable.
An active named savepoint refuses isolation changes with CS04074 (#1726).

Snapshot visibility and the catalog capture are fixed at the original BEGIN, including when
an early SET changes READ COMMITTED to REPEATABLE READ after a concurrent commit. PostgreSQL
instead acquires its transaction snapshot at the first query. READ COMMITTED refreshes visibility
per statement. A temporary begin-horizon pin starts before the truncate gate; the transaction
context and catalog capture still share the gate with publication. The pin lasts until the first
admitted data statement or transaction end, protecting an early switch to Snapshot. READ COMMITTED
releases its begin catalog reference at that first statement. Even a refused DDL statement closes
configuration. SET acquires no data locks and creates no further pins. Default BEGIN, auto-commit,
DISCARD ALL and pooled reuse retain Snapshot. Typed isolation APIs still accept Snapshot and
ReadCommitted and refuse Serializable.

At REPEATABLE READ a write of a unique key is refused with CS04005, to be retried, when another
transaction has freed that key since the snapshot: the snapshot still shows the old row. PostgreSQL
inserts and then shows both rows. READ COMMITTED and single statements take the key.

A statement at REPEATABLE READ that deletes or changes a parent key is refused with CS04005 in the
same way when the snapshot still shows a child that another transaction has deleted or moved to
another parent. PostgreSQL takes the parent away and then shows the child without it. A deferred
foreign key looks only at the state at COMMIT.

Reference behavior: PostgreSQL `src/backend/commands/variable.c:576-604` (early changes and
subtransactions) and `src/backend/utils/time/snapmgr.c:293-337` (first-query snapshot).
The conformance corpora are SqlIsolationParserTests, SqlIsolationSyntaxTests and
SqlIsolationWireTests (InMemory and TCP). No disk or wire version changes.

## Storage integrity errors (#1160)

A read that detects storage corruption fails with `CK06003`, naming the database and
page and recommending a verified backup. It never succeeds with the damaged data omitted.
The error is an execution failure over the wire; the connection remains usable.
StorageException subclasses (including slot, journal and storage-transaction failures),
IndexException and IOException become CS06041; I/O has SQLSTATE 58030. Classification
searches wrappers and aggregate branches. Attached-index corruption instead retains
CK06102 alongside the common CK06003 and model diagnostic. CK06003 maps to
XX001. Either failure aborts an explicit transaction, whose caller must roll back before
executing another statement. In autocommit the next statement runs immediately (#1364). A
legitimately reclaimed location retains its existing absence semantics. The engine's
storage-integrity conformance tests cover corrupted media through the executing language.

## Standalone sequences (#1717, SQ-S2)

CREATE SEQUENCE [IF NOT EXISTS] name accepts AS SMALLINT | INTEGER | BIGINT,
START [WITH] n, INCREMENT [BY] n, [NO] MINVALUE, [NO] MAXVALUE, CACHE n and
[NO] CYCLE in any order, each once. MINVALUE/MAXVALUE take an integer unless
prefixed with NO. ALTER SEQUENCE [IF EXISTS] accepts the same options and
RESTART [WITH n]; bare RESTART uses the configured START. START changes that
configured value without restarting. DROP SEQUENCE [IF EXISTS] accepts a name
list and optional CASCADE | RESTRICT (default RESTRICT). Names default to dbo,
share the table/view namespace, and follow the engine's case-insensitive identifier
rules, including quoted names. IF NOT EXISTS atomically skips any occupied relation name
before validating options (PostgreSQL sequence.c:135-159). If a sequence changes during the
Exclusive wait, ALTER and DROP look the names up again. IF EXISTS skips a missing sequence, also
after that wait. DROP validates its entire list before one catalog commit. SQL sequence DDL is
self-committing and is refused inside BEGIN with CS04003, exactly like table DDL.

Defaults are BIGINT, INCREMENT 1, CACHE 1 and NO CYCLE. Ascending sequences use
MINVALUE 1 and the type maximum; descending sequences use the type minimum and
MAXVALUE -1. START defaults to the directional bound. AS changes a bound equal
to the former type limit to the new limit; explicit other bounds remain. CACHE is
accepted metadata: the shared allocator still reserves 32 values durably and does
not keep independent per-session caches. This makes setval immediately visible to
other sessions' next allocation. Type/option errors use CS03069 (22023); exhaustion
keeps the shared identity CS02002 (22003), deliberately differing from PostgreSQL's
2200H. Bounds, cycling and reservations reuse SQ-S1 and SQL format 30.

nextval(name), currval(name), setval(name, integer [, is_called]) and lastval()
return BIGINT. NEXT VALUE FOR also returns BIGINT; AS controls allocation bounds and metadata, without narrowing the result. This stable output type avoids stale projection metadata across a concurrent ALTER AS and differs from SQL Server's declared-sequence return type. Names may be schema-qualified text (with doubled quotes in quoted
identifiers) or numeric sequence object identities. CAST(name AS REGCLASS) and
name::regclass resolve a sequence to its BIGINT object identity for these calls;
REGCLASS is limited to sequences and is not a storable column type. References
resolve for each statement rather than pinning names across DROP/recreate.
NULL arguments propagate NULL. Calls are volatile, evaluated left to right once
per reached row; repeated nextval calls each allocate, except that windows with equal specifications,
or a sort that prefixes another's, evaluate a scalar key once, as PostgreSQL does for equal
specifications (parse_agg.c:1103-1112). Equal scalar keys in other windows, or in one window's PARTITION BY and ORDER BY, evaluate separately;
PostgreSQL's target matching evaluates them once (parse_clause.c:2205-2206,2815-2826).
Equal whole aggregate keys reuse a target's aggregate results (below). Multi-row VALUES assigns
values in written tuple and expression order. INSERT SELECT assigns in the
source's evaluation order. Except for DISTINCT ON, independent sequence outputs evaluate
after ORDER BY and before LIMIT/OFFSET, including ordering by another output's alias or ordinal; these independent outputs
beyond OFFSET + LIMIT are not projected. Every path projects qualifying OFFSET rows in their own
row scopes and consumes their sequence values before discarding them. With DISTINCT ON the
child projects each candidate it reads, including candidates discarded as duplicates.
GROUPING SETS, ROLLUP, CUBE and GROUPING() follow these rules for every completed group,
including subtotals and empty groups, after HAVING.
Rows rejected by WHERE/HAVING consume no projection values. With a fresh s, LIMIT 1 OFFSET 1
returns nextval 2 and leaves 3 next. A sequence output used as a sort key evaluates before sorting
(PostgreSQL src/backend/optimizer/plan/planner.c:2216-2225;
src/backend/executor/nodeLimit.c:91-116). Unordered grouped and correlated inputs apply WHERE/HAVING,
project each qualifying row immediately, discard OFFSET rows and stop at LIMIT.
They retain no deferred input; kept outputs and group state still charge the statement grant. Ordered deferred inputs filter before retention
and use budgeted sorting like sequence-free queries on plain, correlated, grouped and
grouping-set paths. Pagination adds no capacity-based CTAS admission charge; sorting still
charges retained OFFSET + LIMIT candidates. On plain and correlated
paths, fixed collations bound retention by OFFSET + LIMIT; grouped and grouping-set deferral
retains every group that passes HAVING, and deferred collations retain all candidates. Existing grouping-set
group/aggregate state charges still apply equally with and without sequence outputs.
Without ORDER BY the source row order is unspecified;
sequence values are not ordered by transaction commit. Short-circuited expressions
do not call the allocator. Plain EXPLAIN never allocates; EXPLAIN ANALYZE SELECT
executes sequence effects. EXPLAIN also describes sequence DDL without executing it.

currval is undefined until this session calls nextval for that sequence, or
setval with is_called true; lastval is undefined until nextval chooses a sequence.
Both use session state, which survives rollback and statement failures. DISCARD ALL clears
this state and restores the timeout values configured before the session's first statement;
inside BEGIN it reports CS04070 (25001). Host timeout reset values survive repeated discards
and user overrides (PostgreSQL src/include/utils/guc.h:88; src/backend/utils/misc/guc.c:1927-1929,1940-1945).
Statement Ready reports retained sequence entries and settings different from those reset values.
Pool return rolls back an open transaction, then sends the family-declared DISCARD ALL only
when the last Ready still reports retained state. SELECT 1 and idle returns add no reset exchange;
a user DISCARD avoids another reset. Graph and Documents report no retained state. PostgreSQL
src/backend/commands/discard.c:59-78 likewise resets sequence caches with DISCARD ALL. setval
with omitted is_called means true: it changes currval and makes the next allocation
value + increment. False leaves currval/lastval unchanged and makes the next
allocation return value itself. setval does not select a new lastval sequence.
Allocations and setval are nontransactional; rollback leaves gaps. DROP/recreate
gets a new object identity and does not inherit session state. CS04068/CS04069
(55000) identify undefined currval/lastval; CS03073 (42P01) identifies a missing
sequence; CS03075 (22003) identifies an out-of-bounds setval. CS03077 (22023) identifies a malformed sequence reference or invalid runtime call argument.

NEXT VALUE FOR name uses the standard per-row rule: every occurrence of the same
sequence within a projected or VALUES row shares one value. For example,
SELECT NEXT VALUE FOR s, NEXT VALUE FOR s yields two equal values, whereas
SELECT nextval('s'), nextval('s') consumes two values. PostgreSQL does not implement
NEXT VALUE FOR ([CREATE SEQUENCE compatibility](https://www.postgresql.org/docs/current/sql-createsequence.html));
the per-row standard rule is corroborated by [HyperSQL's sequence documentation](https://www.hsqldb.org/doc/guide/databaseobjects-chapt.html)
and [Microsoft's NEXT VALUE FOR contract](https://learn.microsoft.com/en-us/sql/t-sql/functions/next-value-for-transact-sql).
Session/setval behavior follows local PostgreSQL src/backend/commands/sequence.c:867-1044;
option defaults and restart follow :1415-1587. Database roles govern sequence access.
Per-object privileges are outside the dialect (#177).

Sequence calls and REGCLASS remain refused in persisted CHECK, domain, view and SQL
function expressions with CS03074 (0A000). This includes CREATE DOMAIN DEFAULT nextval,
with or without a REGCLASS cast; refusal occurs at declaration. Column sequence defaults use the early-bound
dependency path below: RESTRICT refuses and CASCADE removes dependent defaults. OWNED BY, SERIAL aliases, identity restart/overriding and backfill execute through the SQ-S3 owned-sequence path. Compiled schemas do not declare
standalone sequences, and declared provisioning scripts refuse sequence DDL with
CS03074 until their receipt/ownership model can represent it.

Sequence statements resolve literal and parameter names to object identities and take
Shared object locks through the transaction lock manager before row evaluation.
Constant references lock only their objects. Row-varying names conservatively lock all
sequences in the directory captured at statement execution. Newly created sequences
become visible to the next statement. This blocks ALTER and DROP of unrelated sequences
until transaction end, makes one lock request per captured sequence, and a queued Exclusive request
stalls later dynamic-name statements under FIFO admission. This deliberate directory policy
keeps sequence object waits in the deadlock graph and avoids synchronous evaluation-time lock waits; use
literal or parameter names to limit blocking to their referenced objects.
ALTER, RESTART, DROP and DROP SCHEMA CASCADE take conflicting Exclusive grants and
wait until every holder commits, rolls back or closes. ALTER/DROP also wait for unrelated definition
DDL, including CREATE VIEW and DROP SCHEMA, within the session lock timeout (CS04044).
Sequence object grants precede their shared definition lease. DROP SCHEMA takes sequence grants,
table grants, then its exclusive definition lease. Definition statements never wait for object
grants under the lease. A transaction that has replaced a function keeps the lease until it
ends, and a deadlock with it is reported as CS04065. Shared table/CTAS leases may precede object
grants without blocking sequence DDL. Descriptions are resolved after locking and the lease;
a concurrent ALTER cannot fail a running nextval. Deadlock detection,
lock timeouts and cancellation use the ordinary engine paths. An explicit transaction
retains sequence locks after a failed statement under the existing lock contract.

INFORMATION_SCHEMA.SEQUENCES is read-only and participates in the ordinary immutable
catalog snapshot. Columns are SEQUENCE_CATALOG, SEQUENCE_SCHEMA, SEQUENCE_NAME,
DATA_TYPE, NUMERIC_PRECISION, NUMERIC_PRECISION_RADIX, NUMERIC_SCALE, START_VALUE,
MINIMUM_VALUE, MAXIMUM_VALUE, INCREMENT and CYCLE_OPTION. Precision is 8/16/32/64,
radix 2, scale 0; option values are invariant text and CYCLE_OPTION is YES/NO.
Identity-owned generators are listed alongside standalone sequences so their generated names
are discoverable for currval. This deliberately differs from PostgreSQL, which excludes identity
sequences (src/backend/catalog/information_schema.sql:1696); this engine has no pg_sequences.
Prepared and abandoned generators are hidden, including in retained TRUNCATE snapshots.
Abandoned generators do not reserve relation names; reuse retires their metadata atomically
with the new relation. Catalog loading validates metadata without committing cleanup writes.
Existing result framing carries
all DDL, functions, EXPLAIN and metadata over InMemory and TCP. LIMIT/OFFSET sequence calls evaluate once at execution before the input rows; EXPLAIN still has no effects. Detached evaluation without a statement scope refuses CS03076 (0A000). NEXT VALUE FOR is limited to row value positions: predicates, aggregate arguments, grouping keys, direct ordering expressions and row counts refuse CS03076 before allocation; ordering by a projected alias remains valid.
Subqueries at any depth, derived tables, CTE definitions (including unused ones), and
CASE/COALESCE/NULLIF arguments also refuse NEXT VALUE FOR with CS03076 during planning,
following Microsoft's cited contract. Each remaining projected or VALUES row owns a
disposable cache scope; nested executions save and restore the outer cache. INSERT SELECT
assigns a distinct value to each row while sharing repeated standard occurrences within it.
RETURNING lists containing sequence calls evaluate before the global apply gate, keeping
durable reservation and setval commits outside that gate. INSERT SELECT reads its source to the
end before such a list runs, and keeps one batch if a target default draws from a sequence or
the statement has DO UPDATE, so those calls run first. Sequence effects remain nontransactional.

## Generated columns

`CREATE TABLE t (n INT, g INT GENERATED ALWAYS AS (n * 2) VIRTUAL)`
evaluates g when a statement reads it. Omitting VIRTUAL has the same meaning.
`ALTER TABLE t ADD COLUMN h INT GENERATED ALWAYS AS (n + 1) STORED`
writes the assignment-converted result into each row. Both CREATE and ADD
accept both kinds. For example, a zero divisor in a nullable virtual expression
can be inserted successfully. Reading that expression fails with CS02001.
The same STORED expression fails during the write or backfill.

* Both kinds require an immutable row-local expression. Inputs can occur anywhere
  in the declaration and may include identity columns. The binder checks every
  branch and assignment conversion at declaration. A self-reference, either kind
  of generated input, a foreign qualifier, parameter, subquery, aggregate or
  nonimmutable function reports CS03087. System columns including tableoid report
  CS01015. Windows report CS05076, sequence access CS03074, unresolved functions
  CS01016 and a known set-returning function in scalar position CS01094.
  Incompatible assignment types report CS02064.
* VIRTUAL requires built-in types, functions and conversions throughout the
  expression. Domains on the result, inputs or casts and user-defined functions
  or conversions report CS03090 even in unchosen branches. STORED can use a
  domain or immutable user-defined function. Dropping a dependency reports
  CS03302. Replacement must preserve the signature (CS03304) and immutability
  (CS03087) and leaves existing stored results intact.
* BY DEFAULT, duplicate generation, DEFAULT (including DEFAULT NULL), identity
  and serial combinations report CS00003. An explicit assignment reports CS03088
  even with OVERRIDING or an empty source. Use DEFAULT in VALUES or UPDATE.
  With no target list, INSERT maps N values to the first N live columns in
  declaration order. A generated position within that prefix requires DEFAULT.
  Omitted trailing positions are filled automatically. Name the input columns
  to skip a generated position in the middle. INSERT SELECT has no DEFAULT placeholder.
* Defaults, identity and ordinary assignments supply the inputs. EXCLUDED sees
  the insert proposal. RETURNING sees the final action row. Each UPDATE, including
  MERGE, ON CONFLICT and referential actions, recomputes stored expressions.
  NOT NULL (CS03024) and CHECK (CS03038) evaluate virtual values at write time.
  Adding those constraints validates existing rows. A nullable virtual ADD with
  no constraints changes only metadata. A stored ADD rewrites the heap.
* Index keys, predicates, INCLUDE lists, primary keys, UNIQUE and either side
  of a foreign key reject virtual columns with CS03090. An ordinary predicate
  on an input can use its index. A predicate on the virtual result does not
  imply an index condition on that input. On a stored generated referencing
  column, ON UPDATE CASCADE and either event's SET NULL or SET DEFAULT report
  CS03054. ON DELETE CASCADE may remove the row.
* RENAME COLUMN and RENAME TO preserve generation, CHECK and index predicates.
  On tables with virtual columns they also update dependent views and SQL query
  functions, retaining view output names. Ordinary DROP dependency rules apply
  to both kinds. DROP COLUMN and ALTER TYPE on an input report CS03056. Changing
  a generated column's type, installing an identity or changing its default
  reports CS03087. `ALTER TABLE t ALTER COLUMN h DROP EXPRESSION [IF EXISTS]`
  retains stored values as ordinary data. A virtual target reports CS03090
  even with IF EXISTS. An ordinary target without IF EXISTS reports CS03089.
  SET EXPRESSION reports CK00001. There is no conversion between kinds.
* INFORMATION_SCHEMA.COLUMNS shows IS_GENERATED as ALWAYS for both kinds,
  GENERATION_EXPRESSION as canonical SQL and COLUMN_DEFAULT as null.
  The metadata views report stored and virtual generated columns the same way.
  Table-form COPY TO omits both kinds and refuses explicit names (CS01005).
  COPY of a query can export both.

The default, virtual expression restrictions, NOT NULL, index and key limits,
DROP EXPRESSION and COPY TO follow [PostgreSQL 18](https://github.com/postgres/postgres/tree/3d6a828938a5fa0444275d3d2f67b64ec3199eb7/src/backend).
PostgreSQL also supports SET EXPRESSION with restrictions, some ALTER TYPE
changes, tableoid in generated expressions, partitioning, DROP COLUMN CASCADE
and COPY FROM. These remain unsupported here. Partition syntax reports CS00003
and COPY FROM reports CK00001. The SQL engine uses its own diagnostics and
built-in type and function sets, recomputes stored columns even on unrelated
updates and has no pg_attribute.attgenerated.

## Identity columns and owned sequences (#1123, #1717 SQ-S3)

CREATE TABLE and ALTER TABLE ADD [COLUMN] accept built-in integer columns declared
GENERATED ALWAYS AS IDENTITY or GENERATED BY DEFAULT AS IDENTITY. Parenthesized
sequence options are START [WITH], INCREMENT [BY], MINVALUE, MAXVALUE, CACHE, CYCLE,
NO MINVALUE, NO MAXVALUE and NO CYCLE. Each option occurs once; empty parentheses
are invalid. The defaults are increment 1, minimum 1, the integer type's maximum,
START at the directional bound, CACHE 1 and NO CYCLE. Descending generation defaults
to the type minimum through -1. CACHE is metadata; the shared allocator durably reserves
up to 32 values regardless of CACHE. The IDENTITY(seed,increment) lexical alias is ALWAYS.

SERIAL and SERIAL4 mean INTEGER GENERATED BY DEFAULT AS IDENTITY; SMALLSERIAL and
SERIAL2 mean SMALLINT, and BIGSERIAL and SERIAL8 mean BIGINT. This identity interpretation
is an owner decision and deliberately differs from PostgreSQL's implicit sequence/default
expansion (parse_utilcmd.c:389-563). Serial aliases are column declarations; they cannot
name domain declarations. Identity implies NOT NULL, excludes DEFAULT and domains, and
retains the existing one-identity-column-per-table restriction. Definition errors retain
CS03025. Conflicting explicit NULL uses CS00003. Compiled schemas have no identity
metadata and remain version 8; declared SQL scripts use ordinary identity publication.

Every identity owns a shared catalog sequence in its table's schema, named table_column_seq,
with numeric collision suffixes (table_column_seq1, then 2, and so on). It appears in
INFORMATION_SCHEMA.SEQUENCES. Renaming a table or column preserves the sequence name.
DROP TABLE or DROP COLUMN removes owned sequences in the same catalog commit; dependent
external defaults must first be removed. DROP SEQUENCE refuses an identity-owned sequence,
including CASCADE, naming the required column (CS03080). CREATE/ALTER SEQUENCE OWNED BY
[schema.]table.column attaches a standalone sequence to a column in the same schema;
OWNED BY NONE detaches it. Invalid targets or identity ownership changes use CS03081.
Schema CASCADE also removes external defaults depending on removed sequences.

ALTER TABLE t ALTER [COLUMN] c accepts ADD GENERATED { ALWAYS | BY DEFAULT } AS IDENTITY
with optional sequence options, SET GENERATED { ALWAYS | BY DEFAULT }, SET followed by
a sequence option, with SET repeated before additional options, RESTART [[WITH] n], and DROP IDENTITY [IF EXISTS]. ADD GENERATED
requires an already NOT NULL column (CS03078), retains all existing values, and refuses an
existing identity or default. Other forms require an identity (CS03079), except guarded DROP.
Sequence options and SET GENERATED may be combined in any order.
DROP IDENTITY preserves NOT NULL and stored values. RESTART without a value uses START;
SET START only changes future restart metadata. A following identity TYPE change preserves
the live last value and called flag, including pending RESTART and setval(false) positions
(PostgreSQL parse_utilcmd.c:3700-3727; sequence.c:479-480,513-514). Each ALTER statement self-commits and is
refused within an explicit transaction (CS04003).

Omitted values and DEFAULT allocate through the shared sequence allocator. ALWAYS rejects
supplied INSERT values unless OVERRIDING SYSTEM VALUE is present. OVERRIDING USER VALUE
binds and validates assignment coercion before ignoring supplied identity values for either
generation mode. Invalid types, literal text and unknown functions still fail before identity
allocation (PostgreSQL parser/analyze.c:1146, parse_target.c:582-594, parse_merge.c:352).
Unknown string literals and folded text operands under CAST undergo input conversion before discard
(parser/parse_coerce.c:233-249); CAST('abc' AS INT) fails with CS02022 (22P02).
VALUES and MERGE INSERT also report failures from immutable-call and signed-constant
folding before discard. Typed numeric casts and volatile inputs remain unevaluated.
The assignment policy applies to VALUES,
INSERT SELECT, ON CONFLICT and MERGE's INSERT action. If a concurrent FK change adds a SET DEFAULT
sequence dependency to DELETE or MERGE, the engine replans with the required sequence grants
before evaluating the default or mutating rows.
SELECT sources materialize normally
before defaults. UPDATE, ON CONFLICT UPDATE and MERGE UPDATE of ALWAYS identities accept
only DEFAULT; BY DEFAULT also accepts ordinary explicit assignments. Identity allocation
sets the session's currval and lastval, including populated-table ADD COLUMN backfill, and
therefore participates in the existing pool-return DISCARD ALL reset. Rollback and failures
leave gaps. Explicit assignments do not advance the allocator. Exhaustion retains CS02002
(22003). An identity removed during planning triggers replanning. An allocation against a
dropped sequence incarnation reports CS04067 (40001).
UPDATE and DELETE take identity sequence grants only for explicit DEFAULT assignments or
reachable ON DELETE SET DEFAULT actions; other identity-column changes allocate nothing.

Adding a new identity column to a populated table rewrites currently live rows in physical
owner-page/slot scan order. It uses recoverable prepared-owner storage and one atomic catalog
publication: every crash image exposes the old table or the complete new column and enforcing
indexes. Scanned records and retained decoded/conversion chunk buffers count against statement
work and memory accounting. StatementMemoryBudget exhaustion reports CS05067 before publication,
leaves the old table intact and releases every retained charge. A failed copy leaves reclaimable unreachable storage. ADD GENERATED on an existing
column is metadata-only and keeps its values. TRUNCATE RESTART IDENTITY atomically restarts
all sequences owned by every table in the truncate closure; CONTINUE IDENTITY preserves them.

A column DEFAULT may be nextval with a constant name, numeric sequence id or constant REGCLASS
cast, or NEXT VALUE FOR an already published named sequence. It records an early-bound sequence dependency in
the persisted call-identity vector. Reopen retains that identity for NEXTVAL(name),
NEXTVAL(name::REGCLASS), NEXTVAL(name : : REGCLASS), NEXTVAL(CAST(name AS REGCLASS))
and NEXT VALUE FOR (#1770), including the allocator's established reservation gaps.
A dangling or replaced persisted sequence id is catalog damage (CS06061); a normal CASCADE
removes the default, so recreating its sequence name never retargets that default.
DROP SEQUENCE RESTRICT names the dependent default;
CASCADE atomically removes the default. Dynamic references and compound sequence defaults
remain CS03074, as do CHECK, domain, view, index and SQL-function sequence expressions.
Declared provisioning scripts continue to refuse standalone sequence DDL. VALUES expressions
materialize in written tuple/expression order before omitted column defaults are assigned.
NEXT VALUE FOR shares repeated default/VALUES occurrences for each inserted row; INSERT SELECT source
projection and subsequent default evaluation use their respective row scopes. If the statement
calls a sequence and the target has an identity or sequence default, the source finishes
before the target draws its first value. Adding a nonidentity sequence-default column to
populated storage refuses volatile backfill (CS03027). Populated identity additions use the
rewrite described above.

INFORMATION_SCHEMA.COLUMNS retains existing ordinals and reports effective owned-sequence
START, INCREMENT, MINIMUM, MAXIMUM and CYCLE options; COLUMN_DEFAULT remains NULL for an
identity. Nonidentity columns have NULL identity option fields. SCOPE_IDENTITY and
pg_get_serial_sequence remain excluded.

PostgreSQL references: sequence.c:1598-1694 (ownership), tablecmds.c:8322-8680 (ALTER identity),
rewriteHandler.c:930-972,1015-1027 (overrides and UPDATE DEFAULT), and tablecmds.c:2016-2093
(TRUNCATE restart). SQL format 29 refuses format 28 and earlier, without a legacy reader.

## RETURNING contract (#1117)

INSERT, UPDATE and DELETE accept a final RETURNING SELECT list: `*`, target columns,
scalar expressions and aliases. A target name or alias qualifies columns; an alias hides
the original name. INSERT SELECT binds RETURNING only to the target, never to source
relations. Wildcards expand in table column order, pass-through columns keep their names,
and unaliased computed outputs use SELECT's `columnN` names and typing.

INSERT returns stored values after coercion, generated identity allocation and per-row
expression defaults. VALUES and INSERT SELECT preserve source order. UPDATE returns the
new values, while SET expressions still read the original row. DELETE returns the old
values of directly targeted rows; ON DELETE CASCADE rows and SET NULL/DEFAULT children
are excluded. UPDATE and DELETE output order is unspecified. A zero-row write returns
the same typed columns, no rows, and AffectedCount zero.

RETURNING evaluates per row inside the transactional apply step, after that row's write
and index checks, before commit; even immutable calls are not folded during planning.
Any constraint or projection error (including division
by zero) rolls back the entire statement, including inside BEGIN. Previously successful
statements in that transaction remain intact. Results are fully materialized and can be
read after ROLLBACK; an auto-commit result is delivered only after commit succeeds.

QueryAsync returns the rows and SqlResultSet.AffectedCount (n for DML, -1 for SELECT).
ExecuteAsync still returns n and discards rows; ExecuteScalarAsync returns the first
returned cell. ResultComplete already carries this count, with no wire-format change.

SQL Server OUTPUT, RETURNING ... INTO, PostgreSQL OLD/NEW pseudo-relations and
RETURNING WITH (...) are positional CK00001 refusals. A target named or aliased old/new
masks that pseudo-relation name and works normally. Ordinary output/old/new identifiers
retain their quoting rules, and UPDATE accepts a bare output target alias. DELETE's
bare output alias is reserved for OUTPUT detection: `DELETE FROM t output WHERE ...`
reports CK00001; use `AS output` to spell that alias. RETURNING subqueries report
CK00001 naming SUBQUERY in
RETURNING, even after an INSERT SELECT or a supported DML WHERE subquery. Windows also
parse for the binding-time CS05076 placement refusal; ordinary aggregates fail planning with CS05017. Modifying CTE bodies retain
CK00001 and perform no writes. Empty lists and SELECT ... RETURNING report CS00003.
ON CONFLICT ... RETURNING returns inserted and updated rows, excluding skipped proposals (#1118).
EXPLAIN reports the expanded RETURNING projection count and names for INSERT,
INSERT SELECT, UPDATE and DELETE without applying the write or evaluating the projection.

### UPDATE FROM and DELETE USING (#1714)

The parser and canonical renderer accept
`UPDATE t [AS alias] SET ... FROM s1, s2 ... WHERE ... RETURNING ...`
and `DELETE FROM t [AS alias] USING s1, s2 ... WHERE ... RETURNING ...`.
Sources can be stored tables, views, system relations, CTEs and aliased derived queries.
Each source list accepts INNER, LEFT, RIGHT, FULL and CROSS joins, including parenthesized
groups. A direct FULL source needs a mandatory hash equality and a non-throwing ON condition.
Direct NATURAL joins and LATERAL sources report CK00001. A derived SELECT uses SELECT rules.
Plain EXPLAIN describes the target/source association plan without applying the mutation.

The target participates in join order search alongside the sources of UPDATE FROM,
DELETE USING and MERGE (#1629, SQ-Z2). The search considers index probes in either direction.
For a join of up to 64 inputs the search is exact through eight movable inputs and
greedy for larger groups. Outer joins preserve the required side.
A target read fetches the stored version. The place and writer of a row travel with it
through the join. They have no SQL names and take no part in star expansion, USING,
NATURAL joins or comparisons.

SET values, WHERE and RETURNING resolve against the target plus source namespace. SET destinations
remain target columns. An alias hides the original relation name; self-joins require distinct
visible names. Unknown or ambiguous columns use located CS01015, absent tables CS01014, and
duplicate visible relation names CS01019. Each source JOIN ON sees only its own comma item's
join tree, excluding the target and other comma items. Derived source bodies cannot reference
the target or sibling inputs. Source columns in RETURNING
retain type, length, collation and outer-join nullability. Bare RETURNING * follows PostgreSQL
(`src/backend/parser/parse_target.c:1301-1321`): target columns first, then each visible source's
columns in FROM/USING order. JOIN USING preserves its visible output order (merged keys first,
then remaining left and right columns), omitting hidden duplicate keys rather than exposing every
physical association slot. Duplicate result names are allowed; client name lookup selects the
first match and ordinal access distinguishes them. Plain UPDATE/DELETE without sources are unchanged.
Explicit source columns execute. A real visible source named/aliased OLD or NEW
masks that pseudo-relation refusal. A scalar child of SET can read both the target and the source.
Subqueries in RETURNING retain CK00001.
Delimited OLD/NEW qualifiers remain ordinary identifiers through canonical rendering.
Keyword-spelled CTE names, including `over`, `partition`, `window` and `natural`, are
accepted in definitions, qualifiers and DELETE/MERGE USING sources; WITH RECURSIVE
binds as described below.

Namespace behavior follows the local PostgreSQL `src/backend/parser/analyze.c:602-621,2560-2578`.
Target/source associations are collected before SET evaluation or writes. Multiple matching
source associations for one UPDATE target fail with structured CS05068 before any row is written,
even for equal source values. DELETE deduplicates physical targets and retains one source association
for RETURNING; which source is retained and result order are unspecified. Unkeyed equal target rows
remain distinct. UPDATE RETURNING sees new target values and collected source values; DELETE sees
old target values and collected source values. After a concurrent committed target change the
statement begins again and collects the associations anew; in a transaction at SNAPSHOT the change is
the first-updater-wins conflict. Constraint and statement-rollback behavior is the same as plain UPDATE/DELETE.
This deliberately differs from PostgreSQL's first-update behavior at
`src/backend/executor/nodeModifyTable.c:2599-2608`.

A safe WHERE condition over one table can give it an index seek. Equalities between
tables can drive index probes or budgeted hash joins. EXPLAIN shows the chosen paths
and algorithms. WITH definitions and source references share one materialization,
including volatile expressions. Failure/cancellation unwinds new statement locks after undo,
including locks taken by WITH/subqueries, while earlier transaction grants remain held. DELETE
retries retain collected source values and re-acquire source intents before resuming preparation.

UPDATE and DELETE without source clauses choose the same key sets as SELECT, including
target aliases and qualified columns. EXPLAIN shows the ranges of an IndexSeek, a TableScan
or EmptyResult below the mutation. The complete WHERE remains a residual predicate, including
subqueries. Targets are collected through one statement snapshot before any write, so changing
a sought key updates each original target once; RETURNING order remains unspecified (#1274).
Execution falls back to a scan if the bound index was dropped or replaced before execution.

The row-source and target-list model follows PostgreSQL
`src/backend/executor/nodeModifyTable.c:308-330` and
`src/backend/parser/analyze.c:2796-2811`; target-only INSERT scope follows
`analyze.c:1035-1044`. OLD/NEW masking follows `analyze.c:2773-2786`.
Subqueries in the RETURNING projection report CK00001.

Duplicate whole-column SET targets in DO UPDATE fail at binding before any write.
In RETURNING, a real visible target table or alias named excluded remains referenceable;
the EXCLUDED pseudo-relation itself is out of scope.

In immediate mode, multi-row UPDATE validates outgoing foreign keys and incoming NO ACTION foreign keys against
the complete final replacement state (#1667), under Snapshot and ReadCommitted; incoming
RESTRICT is checked immediately and accepts no substitute parent (#1723). It refuses
a dangling child authorized only by a replaced parent key, permits moving a self-reference
with its key, and permits mutually referenced key swaps whose final state is consistent.
A failure leaves every row unchanged.

## INSERT ... ON CONFLICT (#1118)

`INSERT ... ON CONFLICT [(column [, ...]) [WHERE predicate] | ON CONSTRAINT name] DO NOTHING`
and `... DO UPDATE SET column = expression [, ...] [WHERE predicate]` execute for
VALUES, DEFAULT VALUES and materialized query sources. RETURNING follows the conflict
clause and returns inserted and post-update rows only. Skipped rows and false or UNKNOWN
DO UPDATE filters contribute neither a returned row nor an affected count. The affected
count is inserted plus updated rows.

A column target infers every unconditional unique index with the same column set.
Column order and duplicate names do not affect the set. A target WHERE can also infer
[partial indexes](#partial-indexes-1630-sq-p1sq-p2). No matching
unique index reports CS03035 naming the target and table. ON CONSTRAINT accepts any
unconditional unique index name on this table, including a user constraint name, a generated primary-key
name read from INFORMATION_SCHEMA.TABLE_CONSTRAINTS, and a standalone CREATE UNIQUE INDEX
name. The catalog reports all of them as constraints. Unknown names, CHECK and FOREIGN KEY
names report CS03035. A database catalog with primary-key columns requires an enforcing
index at open. DO UPDATE requires a target and reports this at
planning time with CS03035. Untargeted DO NOTHING arbitrates on all unique indexes; with
no unique indexes it inserts normally. Conflicts outside an explicit target still fail
ordinary unique enforcement. If index-only DDL creates, drops or replaces unique indexes while the
statement waits for its table intent lock, the statement binds the current indexes after the wait.
An explicit target whose index was dropped then reports CS03035.

Arbiter keys use the index's collation and temporal normalization, so case_insensitive
'ADA' conflicts with 'Ada'. **NULL conflicts with NULL** in an unconditional unique index,
including in a composite key. This differs from
PostgreSQL's default NULL-distinct behavior.

DO UPDATE expressions see the original target row (qualified by its alias, or table name
when there is no alias) and EXCLUDED. An alias hides the base table name. EXCLUDED contains
the proposed stored values after coercion, defaults, expression defaults and identity
allocation. An unqualified column common to both relations is ambiguous (CS01015).
A target named or aliased excluded makes that qualifier ambiguous too. SET expressions
all read the original target plus proposed row; SET c = DEFAULT uses the normal UPDATE
default resolver, which allocates for identity columns of either kind; any other assignment to
an ALWAYS identity retains CS03025 (PostgreSQL accepts only DEFAULT there). Identity values allocated
for conflicting proposals are consumed, including skipped proposals. Each proposal and
its conflict projection consume defaults before the next proposal (PostgreSQL
src/backend/executor/nodeModifyTable.c:4497,2980); for example identity proposals 2 and 4
with an intervening conflict SET id = DEFAULT write identities 3 and 4.

NOT NULL, domains and CHECK validate every proposed row before arbitration. Foreign keys
validate only inserted and updated rows, so a conflicting DO NOTHING proposal with a dangling
foreign key is discarded without error. Discarded proposals never authorize a self-referencing
foreign key on another inserted row. Self-reference checks use final pending replacements,
so a rekeyed-away parent cannot authorize a dangling child, and a self-reference can move
with its key in one update. Updated rows recheck assigned-column domains, NOT NULL,
CHECK, foreign keys and incoming-reference UPDATE RESTRICT. All writes, index changes and
RETURNING evaluations share one statement bracket; a failure rolls them all back.

DO NOTHING discards duplicate proposed arbiter keys. DO UPDATE cannot affect a row a second
time (CS05036), whether the first effect inserted or updated it. An earlier DO UPDATE
rekey releases its old arbiter key in pending statement state: a later proposal may insert
that released key, matching PostgreSQL's source-order behavior. Keys introduced by an
earlier effect still count as reaching that affected row twice. A false/UNKNOWN filter
locks the existing row but does not mark it affected.

Without requested side-effecting defaults, all keys from every unique index of every proposal
are locked in one sorted batch before arbitration. A requested identity or a default containing
any non-immutable function call uses source-order per-proposal locking: evaluate its defaults,
lock all its unique keys in sorted order, then perform its latest-state lookup and conflict
projection before evaluating the next proposal. This conservative rule includes STABLE and
sequence-like function calls; constants and immutable expressions keep the up-front batch.
DO UPDATE takes live conflicting rows without waiting during arbitration, before evaluating
WHERE; a false/UNKNOWN filter retains the row lock without changing it. Old/new replacement
keys follow in a sorted batch. DO NOTHING takes no conflicting-row lock, checking visibility
under its arbiter key instead (PostgreSQL nodeModifyTable.c:1207-1211). When every proposal
of the statement conflicts and DO NOTHING writes nothing, new arbitration grants are released after
visibility checks. Keeping that transaction open therefore blocks neither UPDATE of the parent nor a
child INSERT referencing it; locks from earlier transaction work stay held.
Upserts hold only table IX, allowing different-key defaulted upserts and plain INSERTs to
progress independently. Reversed multi-row proposal orders can deadlock. The victim begins again
where a write conflict would begin again. At SNAPSHOT, or when a lock of an earlier statement keeps
the cycle closed, its entire transaction must roll back and retry. Consistent row ordering reduces
this exposure, as [PostgreSQL advises](https://www.postgresql.org/docs/18/explicit-locking.html#LOCKING-DEADLOCKS)
(doc/src/sgml/mvcc.sgml:1546-1555).
A latest-state lookup under that key lock sees committed or own entries. **Snapshot**
(the session and autocommit default) aborts retryably with DatabaseTransactionAbortedException
if a conflict was committed after the statement snapshot. In particular, two autocommit
Snapshot sessions racing ON CONFLICT DO NOTHING on a new key insert one row and abort one
contender; retry the aborted transaction. **ReadCommitted** instead skips that row for DO
NOTHING or updates its newest committed version for DO UPDATE. FK validation refreshes
ReadCommitted committed visibility after arbitration; parents committed with the new version
are visible, and other transactions' in-flight parents are excluded. A rolled-back contender's
entry is absent when its key lock releases, so the waiting proposal inserts. This follows
PostgreSQL's [transaction-isolation contract](https://www.postgresql.org/docs/18/transaction-iso.html)
and REPEATABLE READ visibility check (src/backend/executor/nodeModifyTable.c:377-405,2935).
On a contended row, arbitration releases every lock newly acquired by this statement before
waiting, keeps the granted row, takes a new retry mark, then restarts the whole multi-row
arbitration from its first proposal (#1668). Later back-offs retain earlier waited rows too.
This includes FK parent-row waits.
After a successful statement, rows kept by completed waits stay locked until the transaction
ends, even if final arbitration no longer conflicts with them; for example, the holder may
commit a rekey or delete under ReadCommitted.
A row-first UPDATE (including value-only UPDATE), DELETE,
or referential SET action can finish without a key/row deadlock with the upsert's new locks.
ReadCommitted re-arbitrates against committed state and inserts if DELETE removed the
conflict. Snapshot aborts retryably when the holder committed a change it cannot see; a
holder's rollback permits either isolation level to proceed. The wait uses the ordinary
lock manager, so deadlock detection, cancellation and database abandonment still apply.
Pre-statement locks survive back-off, including any upgrades; these retained locks and
reversed multi-row key acquisition can still cause retryable deadlocks. Keeping waited rows
also permits row-against-row deadlocks when multi-row upserts reach rows in opposite orders;
the detector picks a victim, as with PostgreSQL's residual deadlock exposure when avoiding
symmetric back-off livelock (src/backend/executor/execIndexing.c:85-95). Identities and
non-immutable defaults run again on restart, so identity gaps are intentional. No rows are
written before arbitration completes; RETURNING runs only for the final effects, each once.
Each restart holds a superset of the rows it waited for, whose previous holders have finished.
Holding those rows before keys follows UPDATE/DELETE order and immediately re-grants the same
row, preventing an endless hand-off between contenders. Cancellation is checked at every
restart. No lock wait runs inside the apply gate.
Any exception before apply begins releases this statement's new grants, including rows kept
by completed waits and arbiter keys, while an explicit transaction stays active. This includes
cancellation during or after a wait, CS05036, CHECK/NOT NULL violations and an unhandled
deadlock. Locks from earlier transaction work and their upgrades remain held. Once apply starts,
this cleanup never releases locks, even if apply fails; transaction-duration locking applies.
The gated [arbitration conformance cases](../../Assimalign.Cohesion.Database.Sql/tests/SqlUpsertArbitrationConformanceTests.cs)
measure this contract, including FK parent-row back-off and the plain INSERT audit.

The supported shape follows [PostgreSQL INSERT](https://www.postgresql.org/docs/18/sql-insert.html).
Expression, COLLATE, ordering (ASC/DESC/NULLS FIRST/LAST), operator-class
inference, DO SELECT, and subqueries in DO UPDATE SET/WHERE report named CK00001.
The conflict action binds against the target row selected during arbitration and the EXCLUDED proposal.
The parser reports CK00001 naming ON CONFLICT DO UPDATE when it finds a subquery in the
action, including after a VALUES row with a scalar subquery.
EXCLUDED is absent from RETURNING scope; EXCLUDED.column there reports CK00001, unless
a real target table or alias is named excluded, which stays referenceable (PostgreSQL).
MySQL ON DUPLICATE KEY UPDATE and SQLite INSERT OR IGNORE/REPLACE report one CK00001
suggesting ON CONFLICT and execute nothing. These spellings and CONFLICT, DO, NOTHING,
EXCLUDED remain contextual, so stored identifier quoting is unchanged. MERGE executes ordered
actions, BY SOURCE and RETURNING, with target rechecks and final-state foreign keys (#1715, SQ-M2/SQ-M3).

## TRUNCATE (#1716, SQ-T1)

`TRUNCATE [TABLE] [ONLY] name [, [ONLY] name ...] [RESTART IDENTITY | CONTINUE IDENTITY] [CASCADE | RESTRICT]`
empties the complete table set in one catalog publication, returning an affected count of zero.
Omitted policies mean CONTINUE IDENTITY and RESTRICT. Repeated references to a table are
ignored. ONLY is retained in the AST and canonical rendering; there is no table inheritance.
Targets must be stored tables; persisted and system views remain read-only. Schema-owned
tables may be truncated because this changes their data, preserving ownership and definitions.
Foreign keys, defaults, checks, collations, dropped-column layout, frozen missing values and
all indexes remain defined. Neither row DELETE actions nor row scans run.

RESTRICT refuses CS03067 (0A000) unless every referencing table is included, regardless of
whether it contains rows. Self-references are allowed. CASCADE computes the recursive incoming
foreign-key closure, including cycles and tables in other SQL namespaces, independent of
ON DELETE action. The engine recomputes the closure from the named targets at reservation
and publication. It restarts TRUNCATE if a table changes identity or a dependent joins or
leaves the set. It publishes the whole set together. A missing explicit target reports CS01051.
FK declarations also rebind and lock the current parent before validating existing rows.
RESTART IDENTITY resets every identity in the resulting set to its declared START, including
its declared INCREMENT. CONTINUE preserves the allocator's exact in-process next value and
unused reservation block. Reopen still skips reserved values under the existing identity
contract. Standalone sequences follow the separate sequence contract above.

TRUNCATE inside BEGIN is refused with structured CS04066 (25001); prior transaction work
and its active state remain usable. This deliberately differs from PostgreSQL's transaction-safe
TRUNCATE (local reference: src/backend/commands/tablecmds.c:2225-2258).

`CREATE TABLE [IF NOT EXISTS] t [(names)] AS query [WITH [NO] DATA]` infers its columns
from SELECT, WITH, joins, grouping or set-operation output. The default is WITH DATA.
An explicit name list must rename every output; otherwise every output needs a column name
or alias (aggregate names such as count are retained). Missing, blank, duplicate (ignoring
case) or wrong-width names fail with structured CS03068 (42601) before reservation. The complete
list rule matches Cohesion's CREATE VIEW rule; PostgreSQL also accepts a shorter list that renames
only the leading columns (createas.c:167-185).
Types, length/precision/scale, domain identities and collations follow view output inference;
untyped NULL output becomes nullable TEXT. All destination columns are nullable, as persisted
view columns are: source NOT NULL, keys, table checks, column defaults, identity and indexes are not
copied. Domain constraints and domain defaults still belong to the inferred domain type, including
the default's resolved function-call identities. WITH DATA uses normal indexed query planning;
overwide catalog metadata fails with CS05042 at reservation, before source evaluation. Values use ordinary
column assignment and domain validation. Parameters are allowed; their values are copied,
with no persisted query or source dependency.

WITH NO DATA binds and validates output without running the source, its predicates, projections,
aggregates, row limits or functions. IF NOT EXISTS against an existing table skips source binding
and execution; a view or system relation with the target name is still refused. A table name
claimed concurrently by CREATE TABLE, another CTAS or ALTER TABLE RENAME is checked atomically
at publication: the loser reports CS03049 (42P07), or completes as a zero-row no-op with IF NOT EXISTS.
CTAS reports the number of rows written as its affected count in process and over the wire,
matching PostgreSQL's SELECT n completion; WITH NO DATA, empty input and IF NOT EXISTS skips
report zero. It follows existing self-committing DDL:
inside BEGIN it fails with CS04003 (25001), leaving earlier work and the transaction active.
This differs from PostgreSQL's statement-transaction publication. A completed catalog publication
is irrevocable; cancellation after it returns the committed result. A disconnect may lose that
response. The source uses one statement MVCC snapshot. Its retained source output, ORDER BY and ordered DISTINCT may spill under the SELECT rules above, in sessions and declared scripts. A source whose copy fits retains its existing memory admission; a spilled source streams into 64-row copy brackets
and is disposed before the statement ends, releasing its temporary files and result slot.
Unordered and ordered index source output (primary or secondary) spool on refusal. A fitting source whose copy would refuse releases consumed source-cell charges on demand (#1838), including on an in-memory engine without a temp directory. With 1,024-character notes at 262,144 B, all points 80 through 120 complete (sorting spills from 114); with 7,000-character notes at 67,108,864 B, all points 4,690 through 4,710 complete (sorting spills from 4,708). Retained fitting query output and encoded batch buffers share StatementMemoryBudget, with the bounded-copy allowance above after refusal. Unsupported source/record shapes
report CS05067 and leave no table. Temp quota and I/O failures retain CK05 codes and leave
the database online; a declared script keeps its completed prefix and resumes at the failed
CTAS on a later Build. After a completed copy, a counted temporary close failure does
not prevent commit/publication; any leftover file is swept at the next open. WITH NO DATA
executes no sort and creates no temp files.
The destination remains absent until its entire data build and dedicated writer transaction
are durable. Ordinary snapshot isolation follows the builder's single commit: a snapshot taken
before that commit sees no destination rows; one taken after it sees every row once the live
catalog can bind the table at publication, as with a concurrently created table. A snapshot taken
between builder commit and publication therefore sees the complete table after publication.
Statement and BEGIN admission proceed normally through that interval. No snapshot sees a partial
row set. Conversion, domain, budget, cancellation and storage failures before
publication leave no table. Crash recovery sees no table or the complete table, and reclaims
abandoned owners. SQL remains format 29; existing kind-14 reclamation records suffice.

CTAS holds the shared definition lease for its entire source query and build, following CREATE
INDEX's precedent. Other sessions' CREATE/DROP of views, functions, domains and schemas wait
until that lease ends. Its statement epoch also delays reclamation of owners retired
meanwhile. Source reads retain their single statement snapshot while table DML/DDL runs concurrently.
References: local PostgreSQL src/backend/commands/createas.c:90-109,167-185,242-283,342-349
(SELECT n completion), src/backend/rewrite/rewriteHandler.c:1301-1312 (domain default fallback)
and src/backend/nodes/makefuncs.c:565-582 (CTAS creates columns without source constraints).

A snapshot captured before publication can read the same old rows after TRUNCATE commits,
in process and over InMemory/TCP. Tables receive fresh physical owner identities. A statement
uses the names of the catalog as it is when the statement is bound and reads the rows of its
snapshot (#2315). After `TRUNCATE t` and `ALTER TABLE t RENAME TO u` an older transaction finds
its rows under `u`, and `t` is unknown (CS01014). After `RENAME COLUMN a TO b` it reads the old
values under `b`, and `a` is unknown (CS01015). A name another table took means that table,
which is empty for the older snapshot. A table dropped after its replacement is unknown. A view
or function with the new text reads the old rows, and index seeks use the retired indexes.
The same holds after a table rewrite: RewriteTableAsync, ALTER COLUMN TYPE, or an identity or
stored generated ADD COLUMN. A column whose values were made by a rewrite is not known to a
transaction older than the rewrite, and neither is a virtual column added after it. A column
dropped since is unknown, a column added since reads the value it was added with, and after
ALTER COLUMN TYPE the older transaction reads the stored type.
Direct joins, joining views and joins with untouched tables use that same snapshot. A statement snapshot
retains its owner even when auto-commit or ReadCommitted binding starts after publication.
DML rebinds before writing. This includes INSERT SELECT and joins inside subqueries, views
and WITH bodies. A fixed snapshot that still needs a retired table reports CS04006, under the
old name or a new one. Run the statement in a new transaction. Current readers see empty
replacements. Deferred
reclamation frees old rows and indexes only after all older transaction and statement pins end.
Prepared storage is also durably reclaimable if cancellation, an exception or a crash prevents
publication; recovery sees either the complete original set or the complete replacement set.
No disk layout, record kind or wire framing changes.

Grammar/defaults and duplicate handling follow PostgreSQL src/backend/parser/gram.y:7239-7256
and src/backend/commands/tablecmds.c:1915-1917; closure/refusal follows
src/backend/commands/tablecmds.c:2033-2090 and src/backend/catalog/heap.c:3701-3782.

## Users and roles

A user belongs to the current database. An owner can issue these statements.

```sql
CREATE USER [IF NOT EXISTS] name WITH PASSWORD { 'text' | @parameter }
    ROLE { reader | writer | owner }
CREATE USER [IF NOT EXISTS] name FROM EXTERNAL PROVIDER ISSUER 'issuer'
    { SUBJECT 'id' | GROUP 'id' } ROLE { reader | writer | owner }
ALTER USER name [WITH PASSWORD { 'text' | @parameter }] [ROLE { reader | writer | owner }]
DROP USER [IF EXISTS] name
```

Names ignore case. Double quotes allow spaces. The words in these clauses are contextual.
Write `CREATE TABLE user (...)` to create a table called `user`. An external subject or group
belongs to one issuer. Both parts compare exactly. A password has 15 to 1,024 Unicode
characters. Bind the password as a text parameter to keep it out of the statement text and
the logs that the program's observer writes from that text. Protect the connection when
setting a password, whether the value is a parameter or a literal.

`CREATE USER` requires `ROLE`. `IF NOT EXISTS` accepts a taken name without changing the user.
`ALTER USER` needs `WITH PASSWORD`, `ROLE` or both. It preserves omitted values. An external
user accepts only a role change. `DROP USER IF EXISTS` accepts a missing name. A program
declaration protects its user from `ALTER USER` and `DROP USER`. Each change commits
independently. An explicit transaction refuses it with `CS04003`, and a declared script
refuses it with `CS03204`. `EXPLAIN` identifies the operation and the name.

| Minimum role | Statements and operations |
|---|---|
| Reader | `SELECT`, `VALUES`, set operations, `COPY TO`, transaction and savepoint control, `SET TRANSACTION`, `SET CONSTRAINTS`, `DISCARD ALL`, `currval`, `lastval` and `REGCLASS` |
| Writer | `INSERT`, `UPDATE`, `DELETE`, `MERGE`, locking `SELECT`, `nextval`, `setval` and `NEXT VALUE FOR` |
| Owner | `CREATE` (including `CREATE TABLE AS`), `ALTER`, `DROP`, `TRUNCATE` and reading `COHESION_SCHEMA.USERS` |

Each role includes the preceding rights. `EXPLAIN` and `EXPLAIN ANALYZE` require the role of the
inner statement. `ANALYZE` executes queries only. A refusal (`CK07106`) leaves the session and
any open transaction usable. A changed login ends the connection with `CK07110` on the next
request. Connect again to use the current role.

## Statement matrix

The SQL profile covers **102 of 102 declared clauses** in the live engine. `CREATE USER`,
`ALTER USER` and `DROP USER` each have a clause. The profile also covers aggregate FILTER (#1720),
MERGE actions and RETURNING. WITH RECURSIVE (#1719) includes one measured clause with
demand-driven recursive fixpoints.
Scalar subqueries in assignments, VALUES rows, row counts and SQL function bodies reuse the
measured SUBQUERY clause. CREATE OR REPLACE FUNCTION, LANGUAGE SQL and BEGIN ATOMIC add
no named clause or reserved word.
Table and query exports share the COPY TO STDOUT clause. Table functions and VALUES
sources use the FROM, JOIN, VALUES and LATERAL clauses. Profile coverage is
**102/102**. Including `generate_series`, 121 built-in names have execution coverage.
The lexer keeps 115 function tokens and 115 keywords.
The UNIQUE KEYS modifier of IS JSON uses existing expression syntax (+0 declared clauses).
Phase 22 measured 33 of 49.
The earlier 32/48 figure included `JOIN`, `GROUP BY`, `HAVING`, and `SUBQUERY`,
removed in Phase 12e (#1019–#1021), plus a no-op `CAST` removed in Phase 13.
Phase 14 restores `CAST` with actual conversion, type metadata, and wire execution
coverage (#1022). Phase 15 restores `JOIN` for two stored-table inner joins with
an `ON` predicate, including server/client execution (#1019); #1106 extends the same
clause to registered system relations. Phase 16 restores
`GROUP BY` and `HAVING`, including aggregation over the supported inner join
and server/client execution (#1020). Phase 17 adds executable column and expression
`COLLATE`, including persisted defaults, collation-aware index seeks, grouping,
uniqueness, and server/client execution (#1025). Phase 18 restores `SUBQUERY`
for uncorrelated scalar, `IN`/`NOT IN`, and `EXISTS`/`NOT EXISTS` queries and
adds transactional `INSERT ... SELECT`, with server/client execution (#1021).
Phase 21 restores literal `ALTER TABLE ADD COLUMN` defaults for populated tables,
including old-row and omitted-column insert values over the wire, and rejects
invalid defaults before mutation (#1023); expression defaults execute under #1121. Phase 22 resolves `ORDER BY`
projection aliases, including aliases inside scalar expressions, and select-list
ordinals through the SQL server/client (#1024). At Phase 22 the count remained 33/49 because
`ALTER TABLE` and `ORDER BY` were already advertised for smaller executable subsets.

Ordinary `ALTER TABLE ... ADD COLUMN` appends a column. The schema script planner keeps
existing columns in physical order even when a C# declaration moves a property. Both
`SELECT *` and `INSERT INTO t VALUES (...)` follow that physical order. Prefer explicit
lists such as `SELECT id, note FROM t` and `INSERT INTO t (id, note) VALUES (1, 'ready')`
when databases can reach the same schema through different sequences of ALTER statements.

All declared clauses have execution coverage. The boundaries below describe each clause's executable forms.

| Statement | Status | Notes |
|---|---|---|
| `DISCARD ALL` | Supported, measured | Clear sequence state and restore the timeout values set before the session's first statement, outside an explicit transaction; pool return uses the existing Execute exchange. |
| `SELECT` | Supported subset, measured | Stored tables, persisted read-only views, virtual system relations, aliased derived queries, table functions and parenthesized VALUES lists, with N-way INNER/LEFT/RIGHT/FULL/CROSS joins and comma items over these source kinds. SELECT supports `DISTINCT`, `DISTINCT ON`, projections and aliases, scalar expressions, `WHERE`, grouping, multi-expression `ORDER BY ASC/DESC` with per-key `NULLS FIRST`/`NULLS LAST`, nonnegative integer `LIMIT`/`OFFSET`, ISO `FETCH FIRST`/`NEXT`, and the SQL Server `TOP` lexical alias. `COUNT(*)`, `COUNT(expr)`, `SUM`, `AVG`, `MIN`, `MAX`, `STRING_AGG`, and `LISTAGG` execute in grouped and ungrouped queries, with DISTINCT/ALL and ordered inputs. See the aggregate contract below. `SELECT` without `FROM` uses one implicit row, including in CTE bodies. |
| CREATE / ALTER / DROP USER | Supported, measured | One owner-only statement per change. See [Users and roles](#users-and-roles). |
| CREATE / ALTER / DROP SEQUENCE | Supported, measured | Standalone integer sequences, guarded DDL, all documented options, restart and list drops; see the sequence contract above. |
| NEXT VALUE FOR | Supported, measured | Per-row sequence value sharing in SELECT, VALUES and SET; refused in RETURNING with CS03076, following Microsoft's OUTPUT exclusion. nextval/currval/setval/lastval remain volatile BIGINT functions. |
| `EXPLAIN` | Supported extension, measured | SELECT, INSERT (including query sources), UPDATE, DELETE or MERGE returns the chosen plan as ordinary rows without executing it. Plain EXPLAIN remains nonexecuting. SELECT-only `EXPLAIN ANALYZE` executes the query and reports actual candidate work (#1522); data changes, including WITH data changes, normally fail `CS05057` (0A000), retaining the earlier `CS04021` read-only catalog refusal where applicable. Sequence DDL is also describable (#1717); other DDL, transaction control and nested EXPLAIN report `CK00001`. Standalone ANALYZE remains unsupported. |
| `FROM function(...)` | Supported subset, measured | `generate_series` and set-returning SQL functions accept optional LATERAL, WITH ORDINALITY and aliases. Only SETOF record calls take typed column lists. [JSON_TABLE](#json_table) declares its own columns and per-path ordinality. See [Table functions and VALUES in FROM](#table-functions-and-values-in-from). |
| `FROM (VALUES ...)` | Supported, measured | Equal-width expression rows, optional LATERAL, optional alias and optional leading column names. |
| Multiple functions in `ROWS FROM` | Recognized, unsupported | `CK00001`. A single call may have an inner record definition. |
| Set-returning calls in scalar positions | Unsupported | `CS01094`, including in a SELECT list and WHERE. |
| `INSERT` / `VALUES` | Supported subset, measured | Optional column list, multi-row literal/scalar `VALUES` including whole-item `DEFAULT`, `INSERT ... DEFAULT VALUES` (one row of defaults, with an optional column list), and transactional `INSERT ... SELECT` with the same destination coercion, defaults, and constraints. Because INSERT VALUES has no input columns, a column reference reports `CS01005` before anything executes (see [INSERT VALUES and counts have no column scope](#insert-values-and-counts-have-no-column-scope-1165)). A scalar subquery has its own query scope and sees the table before insertion. |
| `INSERT ... ON CONFLICT` | Supported subset, measured | Column-set inference, ON CONSTRAINT unique-index names, untargeted DO NOTHING, and targeted DO UPDATE SET/WHERE with target and EXCLUDED scope; inserted/updated RETURNING rows and counts. See the upsert contract above. |
| `UPDATE` | Supported | multi-column `SET`, including `c = DEFAULT` and scalar query results, and `WHERE` (including correlated and uncorrelated subqueries); qualified references in both use the target name or its alias, which hides the base name (PostgreSQL `parse_relation.c:3759`); hidden/unknown qualifiers fail with located `CS01015` before any write and leave an explicit transaction active; aggregates execute inside SET or WHERE child queries and are rejected directly in either clause (see [Grouping and aggregate functions](#grouping-and-aggregate-functions-1020)) |
| `UPDATE ... FROM` / `DELETE ... USING` | Supported | Collected source associations feed SET, its scalar subqueries, WHERE and RETURNING; UPDATE rejects multiple matches with CS05068 before writes, DELETE deduplicates physical targets. EXPLAIN shows sources. |
| `DELETE` | Supported | optional `WHERE`, including correlated and uncorrelated subqueries; aggregates outside a child query are rejected; qualified references use the target name or its alias, which hides the base name (PostgreSQL `parse_relation.c:3759`); hidden/unknown qualifiers fail with located `CS01015` before any write and leave an explicit transaction active |
| `CREATE TABLE` | Supported | `GENERATED ALWAYS AS (expression)` accepts an optional VIRTUAL (default) or STORED. See Generated columns above. Identity columns use GENERATED ALWAYS/BY DEFAULT AS IDENTITY or the SQL Server IDENTITY alias (see identity contract above). `IF NOT EXISTS`, column definitions with parameterized types, `COLLATE <name>`, `NOT NULL`/`NULL`, `DEFAULT <expression>`, column and table `PRIMARY KEY` (see [Clustered tables](#clustered-tables)), `REFERENCES`/`FOREIGN KEY`, `CHECK`, and `UNIQUE`; optional `CONSTRAINT <name>` |
| `CREATE TABLE AS` | Supported | Optional complete output names and WITH [NO] DATA; unpublished durable build and atomic publication. See the CTAS contract above. |
| `ALTER TABLE` | Supported subset, measured | ADD/DROP COLUMN and ADD/DROP CONSTRAINT execute. ADD COLUMN supports `GENERATED ALWAYS AS (expression)` with optional VIRTUAL (default) or STORED. `ALTER COLUMN c DROP EXPRESSION [IF EXISTS]` keeps stored values and refuses virtual columns (CS03090). SET EXPRESSION reports CK00001. Full-definition `ALTER COLUMN c <type> [NULL | NOT NULL] [DEFAULT expression]` retains the validation-only path for nullability, length and precision when storage type, scale, collation and domain stay unchanged; DEFAULT changes on that path use SET/DROP DEFAULT. Tightening and every CHAR length change validate existing values and refuse repadding through that path. Storage-type, scale, domain and collation changes use the shared rewrite; full-definition identity-type changes retain their refusal. RENAME TO, RENAME [COLUMN], ALTER [COLUMN] SET/DROP DEFAULT and SET/DROP NOT NULL also execute (#1122). PostgreSQL TYPE/SET DATA TYPE with optional COLLATE/USING execute through the exclusive rewrite (#1447); see the ALTER TYPE contract below. ADD COLUMN nonvolatile defaults backfill old-row reads and apply to subsequent inserts that omit the column; explicit NULL follows nullability. For ordinary columns, nullable additions without a default read NULL and NOT NULL additions to populated tables require a non-null default. Invalid defaults reject before mutation; expression defaults follow the fast-default contract below. Column COLLATE persists and governs default comparisons. See the default, atomicity and MVCC contract below (#1023). DROP COLUMN changes only the catalog: it rewrites no row, survives a crash at any point on one definition, and SELECTs running beside it read every value in its own column; see the DROP COLUMN contract below (#1241). |
| `TRUNCATE` | Supported | Table lists, per-table ONLY, CONTINUE/RESTART IDENTITY and CASCADE/RESTRICT; auto-commit only; old snapshots retain their rows and defer storage reclamation. See the contract below. |
| `COPY table [(columns)] TO STDOUT` or `COPY (query) TO STDOUT` | Supported | Snapshot-consistent UTF-8 text/CSV with PostgreSQL options. Table exports omit generated columns. Query exports use the SELECT result and its output names. Explicit transactions, files, PROGRAM and binary refuse with codes. See COPY TO STDOUT above. |
| `DROP TABLE` | Supported | `IF EXISTS`; returns after catalog unpublication, with page reclamation asynchronous after older readers finish; the name may be recreated immediately |
| `CREATE SCHEMA` | Supported subset, measured | `CREATE SCHEMA [IF NOT EXISTS] name` persists an empty SQL namespace; AUTHORIZATION and nested schema elements report named `CK00001` errors. Namespace names compare without case and keep their stored spelling. |
| `DROP SCHEMA` | Supported subset, measured | `DROP SCHEMA [IF EXISTS] name [RESTRICT \| CASCADE]`; omission means RESTRICT. CASCADE removes contained tables/indexes and incoming foreign keys atomically, retaining external child tables. Compiled ownership blocks the operation. `dbo` cannot be dropped. |
| `CREATE INDEX` | Supported | `CREATE [UNIQUE] [CLUSTERED \| NONCLUSTERED] INDEX [IF NOT EXISTS] <name> ON <table> (<column> [ASC \| DESC] [NULLS FIRST \| LAST] [, ...]) [INCLUDE (<column> [, ...])] [WHERE <predicate>] [WITH (DROP_EXISTING = ON \| OFF)]`. See [Replacing an index](#replacing-an-index) and [Included columns](#included-columns) for payload limits and [Full-text search](#full-text-search) for USING FULLTEXT. See [Spatial indexes](#spatial-indexes) for USING SPATIAL. |
| `DROP INDEX` | Supported | `DROP INDEX [IF EXISTS] <name> ON <table>` — the `ON <table>` qualifier is required: index names are scoped per table |
| `CASE` | Supported, measured | Simple and searched forms, multiple branches, `ELSE`, implicit null result, and row expressions; alternatives resolve one common type, with ELSE considered first. Incompatible declared alternatives refuse with CS02080 (42804/42846), including skipped branches; see the common-type contract below (#1788). |
| `ORDER BY` | Supported subset, measured | Multiple source-column/scalar-expression keys, projection aliases (bare or nested in expressions), and one-based select-list ordinals execute with ASC/DESC. A bare name looks up the expanded output first. Inside expressions only explicit aliases take precedence over source columns. Qualified references bind to the source. Composes with DISTINCT, LIMIT/OFFSET, supported joins, grouped/aggregate queries, and system relations. Zero, negative, out-of-range, and non-integer numeric ordinals error; `1 + 1` remains a constant expression. Explicit NULLS FIRST/LAST and derived-table output ordering execute; GROUP BY ordinals report `CK00001`. See the ordering contract below (#1024). |
| `IS [NOT] JSON` | Supported predicate (+0 clauses) | VALUE, ARRAY, OBJECT and SCALAR accept WITH or WITHOUT UNIQUE KEYS. JSONB input already has unique keys. |
| `JSON_VALUE` / `JSON_QUERY` / `JSON_EXISTS` | Supported, measured (+3 clauses) | Lax and strict paths, predicates, PASSING, RETURNING, wrappers, quotes, behavior clauses and statement budgets. |
| `CAST` | Supported subset, measured | Built-in conversions in the [conversion matrix](#explicit-conversion-cast-1022-e3) and application-registered casts, in projections, predicates, ordering, and DML expressions, including the SQL server/client. See the exact pair and error contract below. CAST executes in DEFAULT. CHECK restricts casts to [array expressions](#persisting-arrays). |
| Scalar regular-expression calls | Supported subset, measured | Five ordinary function names use the admitted ARE grammar. See [scalar regular-expression functions](#scalar-regular-expression-functions). |
| `[NOT] SIMILAR TO` | Supported subset, measured | Whole-string match with an optional scalar ESCAPE expression. See [regular expressions](#regular-expressions). |
| `COLLATE` | Supported subset, measured | Column and expression overrides support `binary`, `case_insensitive` and `case_accent_insensitive`. Effective collation governs comparisons, `LIKE`, ordering, grouping, `DISTINCT` and unique keys. See the collation contract below. |
| `JOIN` / `USING` / `LATERAL` | Supported subset, measured | N-way INNER (or bare JOIN), LEFT [OUTER], RIGHT [OUTER], FULL [OUTER], CROSS and comma joins over all SELECT sources, with parenthesized join groups. INNER/LEFT/RIGHT/FULL require ON or USING unless NATURAL supplies the join keys. CROSS accepts neither. A WHERE condition between tables joins them as an ON does. FULL requires hash-compatible conditions (CS05070 otherwise). NATURAL and qualified SELECT wildcards execute. A LATERAL subquery, a LATERAL VALUES list or a table function can read preceding FROM items through comma, INNER, LEFT and CROSS joins. See the precise contract below. |
| `GROUP BY` / `HAVING` | Supported subset, measured | One or more grouping expressions; `WHERE` filters input rows and `HAVING` filters groups after aggregation. Composes with supported N-way joins, `ORDER BY`, `LIMIT`, and `OFFSET`, including server/client execution. Ungrouped, unaggregated projected columns are errors. `DISTINCT`/`ALL` and aggregate input `ORDER BY` execute; STRING_AGG and LISTAGG concatenate text. GROUPING SETS, ROLLUP, CUBE, empty sets and GROUPING masks execute; aggregate windows execute; other ordered-set aggregates report `CK00001`. |
| Subqueries / `INSERT ... SELECT` | Supported subset, measured | Correlated and uncorrelated scalar, `IN`/`NOT IN`, `EXISTS`/`NOT EXISTS`, and scalar `op ANY`, `op SOME` or `op ALL` queries in supported SELECT expressions and UPDATE/DELETE WHERE predicates, plus aliased derived tables and transactional insert-source queries. Each body may be a set operation (#1114). All use the outer statement snapshot; nesting is limited to 32 subquery levels, within the statement's expression nesting limit (256 levels by default, `CS00006`). Scalar subqueries execute in UPDATE SET, INSERT VALUES and LIMIT/OFFSET/FETCH/TOP counts. CHECK and DEFAULT permanently refuse subqueries with `CS01075` and `CS01076` respectively. See the subquery contract below. |
| `TOP` / `FETCH` | Supported subset, measured | Row counts, including uncorrelated scalar queries, normalize to LIMIT/Offset plan fields; see [Pagination](#pagination-1107). PERCENT, WITH TIES and DML TOP retain CK00001. |
| `SELECT ALL` | Supported, measured | The explicit default preserves all rows and canonical SQL omits the quantifier. |
| `SELECT DISTINCT ON` | Supported, measured | The first row of each ordered key group survives. See [DISTINCT ON](#distinct-on). |
| DML `RETURNING` | Supported subset, measured | Written-row SELECT list and affected count; see the RETURNING contract below |
| `NATURAL JOIN` | Supported, measured | Derives USING names in left-output order; frozen in views. No common names lowers INNER to CROSS and preserves LEFT/RIGHT with ON TRUE; FULL refuses with CS05070. |
| `UNION` / `INTERSECT` / `EXCEPT` | Supported, measured | Each accepts ALL or DISTINCT (default); available in every query position, with parenthesized operands and combined ordering/paging. See [Set operations](#set-operations-1114). |
| `WITH` (CTEs) | Supported subset, measured | Ordered non-recursive SELECT bodies before SELECT, INSERT, UPDATE, DELETE or MERGE; optional output column lists; also INSERT INTO t WITH ... SELECT |
| `WITH RECURSIVE` | Supported subset, measured | Anchor-typed UNION ALL and DISTINCT fixpoints, demand-driven shared scans, budget/cancellation and EXPLAIN. WITH RECURSIVE before MERGE remains excluded. |
| `WITH RECURSIVE ... MERGE` | Recognized, not supported | CK00001 at RECURSIVE even for acyclic lists; plain WITH ... MERGE binds and executes. |
| `SELECT ... FOR UPDATE` / `FOR SHARE` | Supported subset | One [locking clause](#select-locking-clauses) on the outer SELECT, with optional OF targets and NOWAIT or SKIP LOCKED. |
| `FOR NO KEY UPDATE` / `FOR KEY SHARE` | Recognized, unsupported | CK00001. The lock manager has no key-specific strength. |
| Window functions / `OVER` / `WINDOW` | Ranking, navigation, aggregate and value functions execute | See Window stage; ROWS, RANGE offsets, GROUPS, EXCLUDE and NULL treatment execute, including the peer-based default |
| `CREATE [OR REPLACE] VIEW` / `DROP VIEW` | Yes | Persisted read-only views; DROP defaults to RESTRICT and supports CASCADE |
| `CREATE [OR REPLACE] FUNCTION` / `DROP FUNCTION` | Supported subset | Named parameters and optional LANGUAGE SQL. Scalar results take a single RETURN, optionally wrapped in BEGIN ATOMIC. TABLE and SETOF require one SELECT in BEGIN ATOMIC. Both query forms can read tables and views. DROP takes a type signature. See [SQL definitions](#sql-definitions-and-declared-scripts-e4). |
| `CONSTRAINT` / `FOREIGN KEY` / `REFERENCES` / `CHECK` / `UNIQUE` constraints | Supported subset, measured | Column and table declarations normalize into constraint definitions; UNIQUE lowers to a unique catalog index. NULL is an equal index key: a second NULL violates a single-column UNIQUE constraint. Foreign-key NULL values are allowed; CHECK accepts UNKNOWN and rejects FALSE. CHECK expressions must be deterministic Boolean row expressions with the engine's scalar functions (built-in or registered, `IMMUTABLE` only), each called with arguments its signature accepts (`CS01006` otherwise); parameters and aggregates are excluded. CHECK predicates and DEFAULT expressions are stored as canonical text and parsed once per table version; see [Persisted definitions are canonical](#persisted-definitions-are-canonical). |
| `ON DELETE CASCADE` / `RESTRICT` / `NO ACTION` / `SET NULL` / `SET DEFAULT` | Supported | omitted deletion action defaults to `NO ACTION`; a cascade deletes its whole transitive closure with no depth limit, so a self-referencing chain deletes however long it is (#1164), and a cycle deletes each row once; `DROP TABLE ... CASCADE` is not supported |
| `ON UPDATE` | Supported | CASCADE, SET NULL, SET DEFAULT, RESTRICT and NO ACTION; defaults to NO ACTION. Either order beside ON DELETE, once each. UPDATE_RULE reports the stored action. Actions execute on UPDATE, UPDATE FROM, ON CONFLICT DO UPDATE and MERGE, including self-references and mixed delete/update chains. Stored key representation changes fire actions even under an equality collation; NULL keys use MATCH SIMPLE. RESTRICT checks existing children immediately and rejects parent substitution; NO ACTION accepts another final parent and checks at the selected constraint time. SET DEFAULT evaluates per row, including sequence/identity defaults; absent defaults assign NULL. Conflicting cascade assignments fail with CS05085 (27000); the whole statement rolls back. |
| `START TRANSACTION` / `BEGIN [WORK\|TRANSACTION]` / `COMMIT [WORK\|TRANSACTION]` / `END` / `ROLLBACK [WORK\|TRANSACTION]` | Supported | Spellings map to the existing BEGIN/COMMIT/ROLLBACK session commands (+0 clauses). Like every SQL statement, a valid spelling without `;` receives informational CS00009, with no error or warning; with `;` it has no parser diagnostics. START and WORK are contextual, so columns named start/work remain valid. END takes no suffix; without a transaction its CS04002 message names COMMIT. Commit and rollback observe caller cancellation only before their end starts (#1246); a pre-canceled explicit end leaves the transaction usable. Once execution completes, automatic commit ignores caller cancellation and delivers the committed result; real append and durability failures retain their normal errors. Catalog DDL that self-committed finishes mandatory cleanup with CancellationToken.None and delivers its committed result even if the caller canceled; a successful CREATE TABLE requires no retry and exists once after reopen. `SqlCommitCancellationConformanceTests` covers the end boundary and committed rows after reopen. END WORK/TRANSACTION, AND [NO] CHAIN, BEGIN TRAN/named transactions and COMMIT PREPARED stay CS00003. ABORT [WORK\|TRANSACTION] and PREPARE TRANSACTION stay CS00002; TRANSACTION alone is not a statement. |
| `DEFERRABLE` / `SET CONSTRAINTS` | Supported for foreign keys (+2 clauses) | Column and table declarations set the initial mode. SET CONSTRAINTS changes the selected modes and IMMEDIATE checks outstanding references. A failed COMMIT reports CS03039 and rolls back. |
| `BEGIN` / `START TRANSACTION ... ISOLATION LEVEL` and `SET TRANSACTION ISOLATION LEVEL` | Supported (+2 clauses) | READ COMMITTED, READ UNCOMMITTED and REPEATABLE READ execute; SERIALIZABLE is CS04073. SET is early-block-only, with an outside-block CS04071 warning/no-op and CS04072 late-state refusals. See Transaction isolation (#1012) for mode lists, timing and begin-snapshot semantics. |
| `MERGE` | Ordered actions, BY SOURCE and RETURNING, ReadCommitted target rechecks and mixed-action final-state foreign keys | Existing constraint/action codes; CS04064 for target conflicts in a Snapshot transaction |
| `GRANT` | Not in the dialect | `CS00002` |

CREATE INDEX and constraint backing builds retain the table lock and statement snapshot while
committing at most 64 index entries per physical bracket (#1808). A build sorts its entries in runs
that take up to half of the statement memory grant, so it needs no temporary space and refuses
CS05067 only when one entry does not fit. Metadata publishes once after all chunks succeed; a failed
build leaves the previous schema available. DROP INDEX retains pages for old snapshots and statement
handles, then reclaims only that index's physical owner.

## SELECT locking clauses

The optional final clause follows ORDER BY and pagination.

```sql
FOR { UPDATE | SHARE } [ OF table_or_alias [, ...] ] [ NOWAIT | SKIP LOCKED ]
```

For example, two workers can each claim one pending job in a transaction.

```sql
BEGIN;
SELECT id FROM jobs WHERE pending ORDER BY id LIMIT 1 FOR UPDATE SKIP LOCKED;
```

Update the chosen job in the same transaction and commit before requesting the
next job. FOR UPDATE takes an exclusive row lock. FOR SHARE allows other readers
to lock the same row for sharing and blocks writers. An upgrade to an exclusive
lock waits for any other sharers. Ordinary snapshot readers can still read the row.

Each OF item names one unqualified FROM relation, using its alias when one was
given. With no OF list every FROM relation is a target. A join result locks each
target's contributing row. Use OF to restrict an outer join to its preserved side.
The execution plan shows `LockRows` with its strength, targets and wait policy.
Plain EXPLAIN takes no row locks. EXPLAIN ANALYZE executes the statement.

The executor applies WHERE and ordering before locking and locks only returned
rows. An unavailable row normally waits, subject to cancellation, deadlock
detection (CS04065) and the lock timeout (CS04044). NOWAIT fails immediately
with CS04077 (PostgreSQL 55P03). SKIP LOCKED can wait for table intent. It tries
each candidate's row locks without waiting. If any one is busy, the executor releases
the grants for that candidate and continues. OFFSET discards rows before locking.
After OFFSET, only successful candidates count toward LIMIT. An unordered scan or an
index that supplies the order can stop as soon as enough jobs have been claimed.
Other orders require a sort of the qualifying input, which can use temporary files.
The subset depends on other transactions and is suitable for queues.

A concurrent commit that changes or deletes a selected version makes the statement
begin again after the lock is granted. It reads the new state and applies the predicate
and the order to it. In a transaction at SNAPSHOT the change causes a retryable CS04064
(40001).

All locks and version checks complete before the first result row is delivered.
A conflict partway through the statement returns an error with no result prefix.
An explicit transaction holds locks through COMMIT or ROLLBACK. ROLLBACK TO
restores the locks and modes held at the savepoint. Autocommit releases them at
statement end. Each locking SELECT admits up to 10,000 distinct physical row
keys. Exceeding that limit reports CS04078 without table lock escalation.
The statement memory budget also applies.

The parser and planner reject the following forms before taking table or row locks.

| Code | Condition |
| --- | --- |
| CK00001 | FOR NO KEY UPDATE or FOR KEY SHARE. READ ONLY transaction mode is itself unsupported. |
| CS00003 | Malformed clause, qualified OF name, incomplete strength or conflicting wait options |
| CS01079 | Lock in a subquery, derived query, CTE body, view definition, INSERT source, CREATE TABLE AS query, COPY query, SQL function body or cursor declaration |
| CS01080 | More than one locking clause on a SELECT |
| CS01081 | UNION, INTERSECT or EXCEPT, including a lock on a parenthesized operand |
| CS01082 | DISTINCT or DISTINCT ON |
| CS01083 | GROUP BY, including grouping sets |
| CS01084 | HAVING |
| CS01085 | Aggregate at this query level |
| CS01086 | Window function at this query level |
| CS01087 | Set-returning function in the SELECT list |
| CS01088 | System relation as a target |
| CS01089 | View as a target |
| CS01090 | Derived table, CTE, table function or VALUES source as a target |
| CS01091 | Target on the nullable side of an outer join |
| CS01092 | Missing, unknown or ambiguous lock target |

The function catalog has no set-returning signatures. CS01087 recognizes
`generate_series`, `generate_subscripts`, `unnest`, `json_array_elements`,
`jsonb_array_elements`, `json_each` and `jsonb_each` when the catalog has
no overload for the name. A registered scalar function keeps its usual meaning.

PostgreSQL accepts locks before pagination, combines several strengths and wait
policies and can propagate locks into subqueries. This dialect uses one final
clause and direct base-table targets only. OFFSET rows take no row locks here.
The READ COMMITTED conflict rule and per-statement key limit also differ.
The reference is PostgreSQL commit `85f55534e80b633bdb7bfc91eaa5793021d6bf66`,
including [the grammar](https://github.com/postgres/postgres/blob/85f55534e80b633bdb7bfc91eaa5793021d6bf66/src/backend/parser/gram.y#L13119-L13176),
[locking analysis](https://github.com/postgres/postgres/blob/85f55534e80b633bdb7bfc91eaa5793021d6bf66/src/backend/parser/analyze.c),
[wait policies](https://github.com/postgres/postgres/blob/85f55534e80b633bdb7bfc91eaa5793021d6bf66/src/include/nodes/lockoptions.h)
and [row execution](https://github.com/postgres/postgres/blob/85f55534e80b633bdb7bfc91eaa5793021d6bf66/src/backend/executor/nodeLockRows.c).

## Unique-build failure order (#1444)

CREATE UNIQUE INDEX and UNIQUE/PRIMARY KEY constraint backing builds construct the whole
tree before checking adjacent live keys for duplicates. This also applies to deferred index
and constraint builds. An oversized encoded key (CS05042) encountered during construction
can take precedence over a duplicate (CS03037) that occurs earlier in storage order.

Inline CREATE UNIQUE INDEX reports the smallest duplicated live key in encoded index order,
rather than the first duplicate in storage order. A safe scalar offending value, when included,
comes from that key. PostgreSQL likewise checks equality in sorted unique builds before the
row-reference tiebreaker (`src/backend/utils/sort/tuplesortvariants.c:1655-1698`); dead tuples
are excluded from its uniqueness check (`src/backend/access/nbtree/nbtsort.c:440-443`).
NULL components compare equal in unconditional unique indexes. [Partial indexes](#partial-indexes-1630-sq-p1sq-p2)
use their own NULL rules.

## Persisted read-only views (#1124)

`CREATE [OR REPLACE] VIEW [schema.]name [(column, ...)] AS query` stores a
canonical SELECT or set-operation body. A body can have its own non-recursive WITH,
subqueries, joins, table functions, VALUES sources and grouping. A view over constant
VALUES alone has no object dependencies. Function identities and the objects used by
source expressions are checked again on rebind. Projection `*` is expanded at every query level,
including derived queries, CTEs and set operands, so later ADD COLUMN does not
change the view. Every input column reference is stored with its bound qualifier;
rebind rejects a changed C: identity with CS03033. An explicit column list must match the output count exactly
(the ISO rule); output names must be unique. Parameters are refused at CREATE.
Bodies receive the same SELECT-subset diagnostics as standalone queries.

Tables and views share a relation namespace. Colliding CREATE TABLE is refused
even with IF NOT EXISTS. Views retain schema identity: `dbo.v.column` and
same-name views in two schemas work independently. Views are read sources in
FROM, either JOIN input, subqueries and INSERT SELECT. Outer WHERE, GROUP BY,
ORDER BY, LIMIT and FETCH work over view columns. Each reference materializes
its body once under the caller's statement snapshot, costing O(body rows);
there is no merging or predicate pushdown. Body ordering/windowing follows the
existing derived-body rules. Overloaded functions in ORDER BY expressions use the
completed projection types when their arguments name output aliases. Those aliases
are not input dependencies. Cached bodies use scans for table and join inputs;
LIMIT, OFFSET and FETCH count expressions run once per execution in the current
statement context.

OR REPLACE retains every existing column's name, order, type, type modifiers,
domain and collation and permits appended columns only. Incompatible replacement
and dependency cycles fail atomically. Definitions are parsed once per immutable
view and bound once per catalog generation; recorded function identities keep a
later overload from changing a stored call. COLUMNS uses frozen type metadata without binding a
body, including full length, precision and scale. CASE and COALESCE keep modifiers when every
result alternative has the same type, domain and modifier; otherwise the result is unconstrained.
Identical domains survive CASE, COALESCE and set outputs (PostgreSQL
`src/backend/parser/parse_coerce.c:1360-1363,1658-1660`). USING joins coerce facet mismatches to the
unconstrained common type (`src/backend/parser/parse_clause.c:1680-1700`); persisted CHAR modifier
relabels use an equivalent CASE expression so bare CHAR's length-one default cannot truncate values.
NULLIF keeps its first argument's modifier. Set operations apply the same agreement rule per
column, including function-call operands (PostgreSQL `src/backend/nodes/nodeFuncs.c:327-480`,
`src/backend/parser/parse_coerce.c:1648-1678`). Every view column reports IS_NULLABLE = 'YES',
following PostgreSQL view attributes without NOT NULL (`src/backend/catalog/information_schema.sql:674-676`).
Query output nullability follows current bound sources.
A recoverable body binding failure affects only reads of that view, with a coded error retaining
the original exception; it never blocks open, unrelated reads, metadata enumeration or DROP VIEW.
OperationCanceledException, InsufficientExecutionStackException, OutOfMemoryException,
StorageException (every subtype, including offline, format, journal and slotted-page failures),
and IOException propagate, including through inner exceptions and aggregates. At open, stack
exhaustion retains the larger-stack advisory; reads report CS05004 and StatementTooComplex.

INSERT, UPDATE, DELETE, ALTER TABLE, CREATE INDEX and DROP TABLE require a table
and refuse a view, naming its kind. DROP VIEW refuses a table, including IF EXISTS.
DROP TABLE and DROP FUNCTION/DOMAIN refuse dependent views. DROP COLUMN
and changes of type, length, precision or scale refuse columns a view reads
(CS03302). RENAME TABLE and RENAME COLUMN also refuse dependent reads except
on tables with virtual columns, where the catalog rewrites the bodies. DROP SCHEMA RESTRICT
counts views. DROP SCHEMA CASCADE removes contained views and external views
that depend on its tables or views. DROP VIEW [IF EXISTS] defaults to RESTRICT;
CASCADE removes dependent views. A function that reads a view in either drop set blocks
the operation, including CASCADE. Dependency failures name the view or function (CS03302).
View-specific declaration/replacement failures and oversized records carry structured CS03033
diagnostics in process and over the wire; ordinary query binding diagnostics still apply,
including CS05013 for a column-list count mismatch.

Views appear in TABLES (`TABLE_TYPE = 'VIEW'`), COLUMNS, VIEWS and OBJECT_OWNERSHIP.
VIEWS returns canonical VIEW_DEFINITION, CHECK_OPTION `NONE` and IS_UPDATABLE `NO`.
Session-created views are Adhoc; declared scripts use Schema ownership and atomic
`V:` publication/absence receipts. View DDL requires auto-commit (CS04003 inside
an explicit transaction). The SQL catalog stores views in kind 6. The complete encoded record,
including text, columns and dependencies, is limited to **8,076 bytes**; CREATE
refuses a larger record before publishing anything.

MATERIALIZED, RECURSIVE, TEMP/TEMPORARY, IF NOT EXISTS, WITH (options), and
WITH [LOCAL|CASCADED] CHECK OPTION are excluded with CK00001 at CREATE.
CREATE RECURSIVE VIEW, materialized and updatable views remain future work. Ordinary views may contain WITH RECURSIVE. DROP VIEW CASCADE
is included by the owner ruling for this item, superseding the original T2 exclusion.

## SQL namespaces (#1030)

A SQL schema is a namespace. Every new database persists `dbo` as an ordinary
Adhoc namespace. SQL refuses its removal with `CS03031`. The unnamed
`database.Schema(...)` callback uses `dbo`. Each `database.Schema(name, ...)`
callback names one namespace. The migration planner emits CREATE SCHEMA even
for an empty named schema and DROP SCHEMA with RESTRICT after its tables.
Moving a table between schemas drops its rows. References default to the
schema of the referencing table. Domains belong to the database.

`CREATE TABLE s.t`, unguarded `DROP TABLE s.t`, `ALTER TABLE s.t` and table-qualified
`CREATE INDEX ... ON s.t` / `DROP INDEX ... ON s.t` require an existing namespace
(`CS01028`, PostgreSQL SQLSTATE 3F000). `DROP TABLE IF EXISTS missing.t` succeeds as a
no-op, retaining its declared-script absence receipt. Reads and ordinary DML of `missing.t`
retain the missing-relation `CS01014` (42P01). Unqualified table names
use `dbo`; an unqualified REFERENCES target uses its child table's namespace. A table created
as `Sales.t` after `CREATE SCHEMA sales` reports `sales` in TABLES and SCHEMATA.
INFORMATION_SCHEMA and COHESION_SCHEMA are reserved virtual namespaces: CREATE/DROP SCHEMA
and CREATE TABLE in either receive `CS04021`, including existence guards.

Duplicate namespaces receive `CS03029` unless IF NOT EXISTS is supplied. RESTRICT on a
nonempty namespace receives `CS03030`: it cannot be dropped because other objects depend
on it. CASCADE removes every contained table/index and each external incoming FK in one
catalog transaction; external tables and their rows survive. Tables referencing an external
parent disappear without changing that parent. Namespace, table and index compiled ownership
and external child ownership are checked before commit using the existing ownership diagnostic
with operation `DROP SCHEMA`. Both schema statements are self-committing DDL and receive
`CS04003` inside an explicit transaction.

DROP SCHEMA acquires table locks before its exclusive definition lease and revalidates the
namespace contents before publication. If they changed, it starts again with the current contents.

After DROP SCHEMA/TABLE/INDEX or ALTER TABLE commits its catalog change, caller cancellation
cannot interrupt required binding or live index-directory cleanup. Cleanup attempts every
affected object before reporting aggregated failures; DROP's retired pages remain subject to
asynchronous reclamation.

AUTHORIZATION, including the form with no explicit namespace name, is rejected with CK00001
naming AUTHORIZATION. Nested CREATE/GRANT schema elements are rejected with CK00001 naming
schema elements, including with IF NOT EXISTS. SCHEMA and AUTHORIZATION stay contextual;
ordinary identifiers named schema or authorization retain their quoting and binding behavior.

SQL record-space format **21** adds namespace record kind **15**. Earlier databases whose
tables only named namespaces are refused without synthesizing records or writing during open.
Export with the matching old engine, drop and recreate the database, explicitly CREATE SCHEMA
for each non-dbo namespace, then import. There is no upgrade path. The new format also fences
older engines, which cannot decode kind 15.

Reference semantics: PostgreSQL `src/backend/parser/gram.y:1164-1168` defaults DROP to RESTRICT;
`:1578-1629` defines CREATE SCHEMA and rejects elements with IF NOT EXISTS;
`src/backend/catalog/namespace.c:673-683,3605-3616` distinguishes namespace creation lookup;
`src/backend/commands/tablecmds.c:1498-1506,4534-4539`, `src/backend/tcop/utility.c:1480-1483`
and `src/backend/catalog/namespace.c:526-531` distinguish missing namespaces in table/index DDL;
`src/backend/parser/parse_relation.c:1463-1487` supplies missing-relation lookup;
`src/backend/catalog/dependency.c:1163-1170` supplies dependent-objects wording; and
`src/backend/catalog/pg_constraint.c:304-324` makes the FK depend on its parent rather than
making its child table depend on that parent. These semantics are verified in process and
through SqlDatabaseServer and Sql.Client.

## Plan descriptions (#1104)

Grammar: `EXPLAIN [ANALYZE] (select | insert | update | delete) [';']`. The wrapped statement retains
normal name binding, parameter validation and planning errors. Plain EXPLAIN never calls its data
executor, including inside a transaction that later commits. Probe estimates may be present;
actual counts remain null. SELECT-only EXPLAIN ANALYZE executes and reports candidate work
(#1522); analysis of data changes is refused before execution. PostgreSQL likewise distinguishes planning from execution
with `EXEC_FLAG_EXPLAIN_ONLY` in `ExplainOnePlan` (local reference clone,
`src/backend/commands/explain.c:562-566,574-576`); Cohesion accepts only the documented data-statement subset.

The result's eight columns, types, nullability and order are the shared
[Execution contract](../../Assimalign.Cohesion.Database.Execution/docs/DESIGN.md#plan-descriptions-1104).
Operator names and seek-bound details belong to the
[SQL engine](../../Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#explain-operator-vocabulary-1104).
SET and VALUES show each scalar child under Subqueries or CorrelatedSubqueries, followed by
the mutation and its normal inputs. MERGE keeps action subqueries under MergeAction. Each
count child carries its LIMIT, OFFSET, FETCH or TOP clause in its plan detail. Plain EXPLAIN
does not execute volatile functions in these children.
An index bound that comes from an enclosing row prints as `outer.column`, and so does the key of a
table whose rows the statement keeps for its subqueries (`KeyedTableScan`).
Rows travel unchanged in existing SQL header/row/complete frames.

## Referential actions

Referential SET NULL and SET DEFAULT update only matching foreign-key columns, using the
ordinary domain, nullability, CHECK, outgoing/incoming FK, MVCC and index machinery.
Immediate NO ACTION and RESTRICT check the complete statement deletion set. Deferred NO ACTION checks the surviving references at validation time. A row also reached
by CASCADE is deleted once and receives no SET action. Any child failure rolls back the
whole delete. Snapshot-isolated SET actions reject child versions newer than the transaction
snapshot; their first-updater-wins diagnostic names the action. ReadCommitted SET actions
validate outgoing references against current parents after a lock wait, including parents
committed by the child writer. SET DEFAULT with no default
supplies NULL; each expression default uses the delete transaction's clock. Unique NULLs
remain equal. SET DEFAULT uses the ordinary DEFAULT assignment
path for identity columns: both BY DEFAULT and GENERATED ALWAYS identities allocate a new value
from their owned sequence, as PostgreSQL's SET DEFAULT does. PostgreSQL-style column lists after SET NULL/SET DEFAULT
report CK00001. Compiled foreign keys support NO ACTION, RESTRICT and CASCADE for ON DELETE
and all five ON UPDATE actions. Both actions default to NO ACTION.

## Statement completeness (#1068)

A request carries exactly one statement, and the parser either consumes all of
it or reports what it could not. One terminating `;` is optional, and comments
may follow it. Any other text after a complete statement reports `CS00003` at the
first token the parser did not consume, and nothing executes: the text-execute
seam throws `DatabaseParseException` (`ParseFailure` on the wire), and a typed
request returns an error result carrying the diagnostics. Until #1068 the parser
checked for leftover tokens only after `CREATE TABLE`, `ALTER TABLE` and
`DROP TABLE`, so every other statement executed the prefix it understood:
`DELETE FROM t WHRE id = 1` read `WHRE` as an alias of `t` and deleted every row.

Required tokens are required. A missing closing `)`, `THEN`, `END`, the `AND` of
`BETWEEN`, the `BY` of `ORDER BY`, the `SET` of `UPDATE`, the `=` of an
assignment, a table, index or column name, or a `VALUES` row reports `CS00003`
where it was expected. A clause keyword in a name position means the name is
missing: `SET a = 1, WHERE id = 1` reports the trailing comma instead of
assigning `(id = 1)` to a column named `WHERE`. `IF NOT EXISTS` (CREATE) and
`IF EXISTS` (DROP) must be complete, and a column's `NOT` must be followed by
`NULL`. A `?` placeholder name never executes, because it is built only together
with an error.

Lexical errors are reported too. A string literal, quoted identifier or block
comment without its closing delimiter would otherwise run to the end of the text
as one token and swallow the clauses after it: `DELETE FROM t /* WHERE id = 1;`
deleted every row. Each reports `CS00003` at its opening delimiter. A character
outside the dialect, such as a stray `?`, `§`, a backtick or a zero-width space,
lexes as `TokenType.Unrecognized` and reports one `CS00003` at the character
(#1101). It used to lex as a one-character identifier, so `SELECT * FROM t ?` bound
`?` as an alias and ran, and `SELECT ? FROM t` returned a column named `?`. The
statement now keeps only its command type: no alias, column or `NULL` placeholder
is built around the character. An operand `?` receives the shared supported-form
message, as does `:name`. A trailing stray `?` retains the generic character message.
A text with more than 256 lexical errors reports the first 256 and one more `CS00003` that
counts the others and spans them. A syntax error between those others is not reported by itself.
Infix `?` tests JSONB existence.
A non-ASCII decimal digit, such as Arabic-Indic `٣` or fullwidth `１`, is a character
outside the dialect too:
only ASCII digits make a numeric literal. It used to lex as an integer, parse
cleanly and then fail at execution with an uncoded `FormatException`. A stray
character before the statement, such as a byte order mark that was not stripped,
is reported once, and the statement after it is not reported as an unknown
command. A numeric literal whose exponent has no digits, such as `1e` or `2.5E-`,
reports `CS00003` at the literal; it also used to fail only at execution.

| Written | Reported as `CS00003` | Diagnostic starts at |
|---|---|---|
| `DELETE FROM t WHRE id = 1` | Leftover text after the DELETE; the message adds that `WHRE` was read as an alias of table `t` | `id` |
| `UPDATE t SET a = 1 WHRE id = 1`, `UPDATE t SET a = 1 FROM u FROM v` | Leftover text after the UPDATE | `WHRE`, the second `FROM` |
| `SELECT ... LIMIT 1 FETCH FIRST 1 ROW ONLY` | two row-limit clauses in one SELECT | `FETCH` |
| `a NOT NULL`, `flag NOT FALSE`, `x NOT y` | `NOT` after an operand must begin a recognized predicate: BETWEEN, IN, LIKE, ILIKE and SIMILAR TO execute. It used to parse as `x AND NOT y` | the token after `NOT` |
| `WHERE id = :id`, `SET a = :a`, `WHERE id = ;`, a statement ending in `WHERE` or `=` | Expected an expression; the NULL literal the parser used to substitute is gone | the token, or the end of the text |
| `WHERE (id = 1`, `id IN (1, 2`, `id BETWEEN 1 2`, `CASE WHEN c 'a' END`, `ORDER id`, `UPDATE t;`, `DELETE;`, `VALUES (1), ()` | The missing token, keyword, name or value | where it was expected |
| `VARCHAR(25 5)`, `DECIMAL(10, 2, 5)`, `VARCHAR(-5)`, `CHAR(MAX)` | Type arguments must be one or two unsigned integer literals, except MAX on VARCHAR/NVARCHAR/VARBINARY | the first offending token |
| `'abc WHERE id = 1`, `"id FROM t`, `/* WHERE id = 1` | Unterminated literal, quoted identifier or comment | the opening delimiter |
| `SELECT * FROM t ?`, `SELECT a # b FROM t`, `WHERE b = ?`, `WHERE id = ١` | A character outside the dialect; nothing is bound around it | the character |
| `SELECT 1e FROM t`, `WHERE a = 2.5E-` | A numeric literal whose exponent has no digits | the literal |
| `SELECT 1; SELECT 2`, `BEGIN; DELETE FROM t`, `COMMIT;;` | A request accepts exactly one statement | the first token after `;` |

`a<-1` and `a <- 1` mean `a < -1`: `<-` is not a SQL arrow (#1647).
`a<--1` is `<` followed by the line comment `--1`, so a missing right operand reports CS00003.
This follows PostgreSQL `src/backend/parser/scan.l:861-932` (comment boundaries and trailing-sign
splitting); `SqlLeftArrowConformanceTests` pins it.

A `--` comment ends before the first line terminator: line feed (LF), carriage
return (CR), next line (NEL, U+0085), line separator (LS, U+2028) or paragraph
separator (PS, U+2029); CR LF is one line break (#1150). The terminator set is the
one `Database.Language/docs/DESIGN.md` records for every language. The comment
used to end only at LF, so `DELETE FROM t -- note<CR>WHERE id = 1;` parsed as an
unfiltered `DELETE` and removed every row, and `UPDATE t SET a = 1 -- note<CR>WHERE
id = 1;` updated every row. The leftover-text rule above could not catch either,
because the swallowed clause was part of the comment token, not text after the
statement. Both now affect exactly one row, on both session seams and over the
wire, and a statement on the line after a comment is leftover text. Text on the
comment's own line is still comment text, vertical tab and form feed do not end a
comment, and a string literal or block comment may span lines. `//` is not a
comment: `/` is the division operator, so `//` is a syntax error.

A recognized clause outside the profile, such as a direct LATERAL source in
DELETE USING, receives a located `CK00001`. Recovery consumes the refused
source and its alias. A derived table, `(SELECT ...) alias`, requires its alias.
Named `:name` parameters are not part of the dialect; bind `@name` or `$1`.

A syntax error is reported once per position: recovery leaves the offending
token in place for the enclosing parser, which finds it already reported. One
mistake can still yield two diagnostics when it breaks two independent rules, for
example an unclosed type argument list followed by a second statement after `;`.

**Signs.** The operand of a sign is itself a unary expression, so `- -1` is
`1`; it used to parse as a negated NULL followed by leftover text. `+` is ISO
unary plus on any operand: `+a`, `+(1 + 2)` and `+@p` parse to a unary-plus node
(`SqlUnaryOperator.Plus`). Directly before a numeric literal the `+` stays part of
the literal, so `+1` is the literal `1` and `ORDER BY +1` remains an ordinal; `+(1)`
is unary plus applied to `1`. Unary plus returns a numeric operand with its value
and type unchanged (`+tiny` is still `TINYINT`, unlike `-tiny`, which computes in
BIGINT) and propagates NULL. Both signs require a numeric operand. When the plan
already knows the operand is not a number (a string or Boolean literal, a
string, Boolean, date/time or other non-numeric column, a predicate, `||`,
`UPPER`/`LOWER`, a CAST to a non-numeric type, or a scalar subquery of such a
type), the statement fails before it reads a row, with `CS02003` (see the
[arithmetic contract](#arithmetic-and-numeric-faults-1069)): `+'abc'`, `+TRUE`
and `-name` fail over an empty table exactly as over a populated one. A sign
directly over a parameter is checked against the value the statement binds, also
before any row is read: `+@p` with `@p = 'abc'` fails with `CS02003` whether or
not the table has rows, and a NULL value propagates. An operand whose type only a
row's value reveals, such as a `CASE` that returns a string, fails with the same
code when the row is evaluated. `+a` and `+(1 + 2)` reported
`CS00003` before unary plus existed. `~` is not a sign of the dialect; see
[Expressions](#expressions).

**ALTER TABLE actions.** `ADD [COLUMN]`, `ADD CONSTRAINT`, `DROP [COLUMN]`,
`DROP CONSTRAINT`, full-definition `ALTER COLUMN`, RENAME and ALTER column default/nullability actions parse.
TYPE/SET DATA TYPE with optional COLLATE/USING also parse. SET SCHEMA, RENAME CONSTRAINT and comma-separated action lists report named `CK00001`.
Other unknown or incomplete actions such as MODIFY, ALTER c INT, ALTER c SET/DROP,
ALTER CONSTRAINT, bare SET, SET TABLESPACE and SET LOGGED report `CS00003` at parse time.
SET SCHEMA is named only when SCHEMA follows SET; syntax diagnostics list all supported actions.
The statement then carries no action node. It used to carry a placeholder
`DROP COLUMN ?` that failed later, in the catalog. A missing action, table name,
column name or constraint name also reports `CS00003`; `ADD` or `DROP` directly
after `ALTER TABLE` is a missing table name. `TABLE` is required: `ALTER INDEX`,
`ALTER VIEW` and other `ALTER <object>` forms report `CS00003` naming the object.

**Unknown functions.** A call to a name outside the engine's function catalog (the
standard library and the functions the application registered on the engine, see
[Builtin functions](#builtin-functions)), the executable profile and the recognized-unsupported
vocabulary fails at plan time with `CS01016` and `Unknown function '<name>'.`, a `DatabaseException`
(`ExecutionFailure` on the wire). The planner checks every expression position
before it binds the statement or reads a row: projections, predicates, joins,
grouping, ordering, `LIMIT`/`OFFSET`, subqueries, DML values and `CHECK`. The
statement therefore fails the same way over an empty table as over a populated
one; the evaluator used to find the name per row, so an empty table succeeded.
Window names, including FIRST_VALUE, LAST_VALUE and NTH_VALUE, are in the executable profile;
a call without OVER fails at binding with CS05076.

**Function arguments (#1189).** A call to an executable function must pass a number
of arguments its signature accepts (the table under
[Builtin functions](#builtin-functions)): `UPPER`, `LOWER`, `LENGTH` and `ABS` take
exactly one, `COALESCE`, `GREATEST` and `LEAST` one or more, COUNT/SUM/AVG/MIN/MAX exactly one, STRING_AGG two, LISTAGG one or two, and only `COUNT`
accepts `*`. Any other call fails while planning with `CS01006`, a
`DatabaseException` (`ExecutionFailure` on the wire), in every position the
unknown-function check covers: projections, `VALUES`, `UPDATE ... SET`, predicates
(`WHERE`, `JOIN ... ON`, `HAVING`), grouping, ordering, `LIMIT`/`OFFSET`,
subqueries, `CHECK` (in `CREATE TABLE`, `ALTER TABLE ADD CONSTRAINT` and `ADD
COLUMN`) and `DEFAULT`. Nothing is read or written, and the statement fails the same
way over an empty table as over a populated one. The message names the function as
written, the counts it accepts, what the call passed and the accepted call forms:

```text
CS01006: Function 'ABS' takes exactly 1 argument but was called with 2. Accepted: ABS(TINYINT) or ABS(SMALLINT) or ABS(INTEGER) or ABS(BIGINT) or ABS(REAL) or ABS(DOUBLE) or ABS(NUMERIC).
CS01006: Function 'COUNT' takes exactly 1 argument or '*' but was called with 2. Accepted: COUNT(*) or COUNT(value).
CS01006: Function 'SUM' takes exactly 1 argument but was called with '*'. Accepted: SUM(numeric).
CS01006: Function 'COUNT' takes exactly 1 argument or '*' but was called with 2 arguments including '*'. Accepted: COUNT(*) or COUNT(value).
```

A call passes `'*'` only when `*` is its sole argument; the parser also accepts `*`
after other arguments (`COUNT(id, *)`, `COALESCE(a, *)`), and such a call is reported
by its full count.

**Overloads (E2).** A function name can carry several overloads, distinguished by their
parameter types. Among the overloads whose count matches, the planner chooses the one
the arguments' types fit best: an exact type, then an implicit widening along INT8 →
INT16 → INT32 → INT64 → DECIMAL → DOUBLE (nothing converts to or from text, and REAL does
not widen), then a polymorphic overload. An integer literal has the smallest of INTEGER
and BIGINT that holds it. A NULL literal or NULL parameter matches any type.
A grouping key or aggregate result keeps its source type. CASE and COALESCE supply
their common result type to overload selection in scalar queries, grouped projections,
HAVING, ORDER BY and windows over groups. A call no overload's types accept also reports `CS01006`, and one that several
accept equally well reports `CS01008` (SQLSTATE 42725); a `CAST` on an argument
chooses. Both are raised while planning:

```text
CS01006: Function 'SUM' has no overload that accepts argument types (TEXT). Accepted: SUM(numeric).
CS01008: Function call 'describe(unknown)' is ambiguous: describe(BIGINT) and describe(TEXT) accept it equally well. Cast an argument to choose one.
```

The engine resolves a call's arguments before the call itself, as PostgreSQL's parse
analysis does, so `COALESCE(name, UPPER())` reports `UPPER`, and `FOO(ABS())` reports
`ABS` rather than the unknown `FOO`. Until #1189 the evaluator evaluated an argument
only when a call had exactly one, so `SELECT ABS(1, 2), UPPER(), COALESCE() FROM t`
returned three NULLs, `CHECK (ABS(c, 1) > 0)` was stored and admitted every row, and
an aggregate with no argument outside a projection (`UPDATE t SET a = SUM()`)
succeeded over an empty table. A wrong aggregate count in a projection failed while
planning already, without a code. A recognized name that does not execute has no
signature, and fails as described above. A database whose catalog stores a CHECK
with such a call does not open; see [Persisted definitions are
canonical](#persisted-definitions-are-canonical).

**Guard.** `SqlStatementCompletenessTests` (Sql.Language) holds a complete statement
form for every profile clause and every `SqlQueryCommandType`, appends leftover
text to each form (words, a literal, `)`, a misspelled clause, text after `;`,
an unterminated string or comment, a character outside the dialect, and words on
the line after a `--` comment for every line terminator), and fails unless every
combination reports an error after the form. A clause added to the profile
without a form fails the test, as does a new statement kind.

## Persisted definitions are canonical

Every SQL expression the catalog persists is stored as **canonical SQL rendered
from its parsed tree**, never as the text the user wrote: a `CHECK` predicate, a
column literal and expression `DEFAULT` (#1121), and
persisted view queries (#1124), which use the same path. `SqlExpressionRenderer` (this
package) produces the canonical text; the engine's one persistence helper renders
it, proves before anything is stored that the text parses back to the declared
tree, and is the only code that reads it back. The canonical form is a function of
the tree alone:

- Keywords are upper case (`AND`, `IS NOT NULL`, `NOT BETWEEN ... AND ...`,
  `CASE ... END`, `TRUE`, `NULL`); collation names are lower case, as the parser
  normalizes them.
- Binary operators, `AND`/`OR` and list separators take single spaces; `!=` is
  written `<>`. Comments and line breaks are dropped.
- Parentheses appear only where precedence needs them: `(qty + 1) * 2` keeps
  them, `((qty - 1) - 2)` becomes `qty - 1 - 2`, `qty - (1 - 2)` keeps them. A sign
  applied to a sign is parenthesized (`- -1` becomes `-(-1)`, never a `--`
  comment), and `+(1)` keeps its parentheses so it stays unary plus. An `AND` or
  `OR` chain is written term by term: `(a AND b) AND c` becomes `a AND b AND c`,
  and `a AND (b AND c)` keeps its parentheses, as it did before chains became one
  node (#1151).
- Literals keep their value: strings double embedded quotes (`'O''Brien'`),
  numbers keep their digits as written (`007`, `1.5e3`, `.5`), and a `+` that was
  part of a numeric literal is gone (`+5` is `5`). Typed literals store parser-normalized
  canonical text: DATE/TIME/TIMESTAMP/TIMESTAMPTZ prefixes, INTERVAL total seconds,
  uppercase X hex, and ordinary quoted text for N strings.
- Names keep their spelling. An identifier is delimited with `"` only when the
  lexer would not read it back as one plain word: a keyword, a builtin function
  name, a word with a positional meaning such as `escape`, a name with spaces,
  punctuation or a combining mark, or a name starting with a digit. `"qty"`
  becomes `qty`, while `"order"` and `"my qty"` keep their quotes; unicode words
  such as `größe` stay bare. Function names keep their spelling (`lower(name)`); a
  user function named like a window function stays delimited (`"rank"(x)`).

For example, `CHECK (QTY>0   and /* upper */ qty<100)` is stored, and reported in
`INFORMATION_SCHEMA.CHECK_CONSTRAINTS.CHECK_CLAUSE`, as `QTY > 0 AND qty < 100`,
and `DEFAULT +5` as `5`. The renderer's corpus and a randomized round-trip test
(`SqlExpressionRendererTests`) pin both the canonical spelling of every form a
CHECK accepts and the invariant that parsing the rendered text yields the same
tree. A CHECK supplied by a compiled schema keeps its author's spelling in the
schema document. The add-on renders it into DDL. The engine binds names, types and
function volatility when executing that statement.

**Size.** A table's whole definition, including canonical CHECK/DEFAULT text and the
resolved function identities (consecutive repeats are compacted), is one catalog record
of at most 8,076 bytes. A CHECK can reach that limit in a few hundred comparisons
regardless of the nesting limit. In auto-commit mode, `CREATE TABLE` or `ALTER TABLE`
rejects an oversized definition with `CS05042` (SQLSTATE `54000`) and the message
`The definition of table '<schema>.<name>' encodes to <n> bytes, more than the 8076
bytes a catalog record can hold.` The statement stores nothing and the session
can run the next statement. Inside an explicit transaction, the engine rejects
table DDL with `CS04003` (SQLSTATE `25001`) before checking the size. The transaction
stays active, so you can run more statements and then `COMMIT` or `ROLLBACK`.

**Parsed once.** The engine parses and binds a table's persisted CHECK and DEFAULT
definitions once per table version — when the database opens, and when a DDL
statement (`CREATE TABLE`, `ALTER TABLE ADD/DROP CONSTRAINT`, `ADD/DROP COLUMN`)
publishes a new version — and caches the result. Validated writes evaluate the
cached predicate; no statement parses catalog text. A dropped, re-created or
altered table is a new version, so no write is ever checked against a stale
definition.

**Opening and repairing definitions.** Stored text that does not parse as one
expression stops the open with `CS06058` and the damaged-catalog hint. If a stored
definition parses but fails to bind, the database opens. A statement that needs
the definition reports `CS01009` (SQLSTATE 42883) for an unavailable function or
an incompatible registered result, or `CS01111` (SQLSTATE 42P17) for other binding
errors. The diagnostic gives the stored text, cause and repair. An explicit
transaction stays active. A declaring engine checks these definitions during
provisioning and fails its build with the same diagnostic.

- Supply the column explicitly to avoid a failed DEFAULT. Repair it with
  `ALTER TABLE t ALTER COLUMN c SET DEFAULT ...` or `DROP DEFAULT` before changing the type.
- A failed CHECK blocks INSERT, UPDATE, MERGE and ON CONFLICT even on empty
  input. DDL that binds or evaluates it fails too. Reads, DELETE, TRUNCATE,
  unrelated DROP COLUMN and DROP TABLE work. Use `ALTER TABLE t DROP CONSTRAINT name`.
- A domain CHECK blocks assignments, casts and arguments of that type. Other
  updates work. Move dependent columns to their base type with `ALTER COLUMN c TYPE ...`
  and remove other dependencies before `DROP DOMAIN` and `CREATE DOMAIN`.
- A failed partial index is unavailable to reads and blocks all DML that would
  maintain it. TRUNCATE works. Use `DROP INDEX name ON t`.
- STORED values remain readable. Writes that recompute them fail. Use
  `ALTER TABLE t ALTER COLUMN c DROP EXPRESSION` to keep the values. VIRTUAL
  columns fail on evaluation, including filtering and ordering. Either kind
  supports `ALTER TABLE t DROP COLUMN c` subject to dependency checks.
- A failed SQL function body blocks calls. Use `CREATE OR REPLACE FUNCTION` or
  `DROP FUNCTION`. Stored callers report `CS01009`.

Reopening with the original application registration can also restore the definition.

Canonical storage is part of data-storage format 4;
text from earlier formats is not migrated, and a database on an earlier format
whose catalog holds a CHECK or DEFAULT fails the open with a format error that
says so.

**Binding is not re-validation.** Opening a database binds each stored CHECK —
its columns and collations resolve, each function call binds to its recorded signature
and remains Immutable, and it is a Boolean row predicate the engine can evaluate — but
does not apply again the rules `CREATE TABLE` and `ALTER TABLE` use to accept one,
such as the sign operand check or the restrictions on scalar `CAST`. Those rules may tighten in a
later release; a predicate an earlier release accepted keeps opening and is
enforced as stored, and a row it cannot evaluate fails its own statement with the
evaluator's coded error.

A stored `COALESCE()` has no recorded call identity. Its arity error raises
`CS01111` when a statement needs the definition.

## DISTINCT ON

```sql
SELECT [ ALL | DISTINCT [ ON (expression [, ...]) ] ] select_list ...
```

Every SELECT body accepts the same quantifiers, including a view definition, a scalar
subquery, a derived or LATERAL table, a CTE, a set operand, INSERT SELECT and CREATE TABLE AS.
ALL is the default and disappears from canonical SQL. Plain DISTINCT compares whole output rows.
DISTINCT ON compares only its listed keys. WHERE, grouping, HAVING and window evaluation finish
before DISTINCT ON chooses the first row of each group. OFFSET and LIMIT then count surviving
groups. In an unparenthesized set operand, DISTINCT ON belongs to that SELECT and a final
ORDER BY belongs to the combined query. Parenthesize the operand to order its own rows.

Keys bind like ORDER BY expressions, including output names and one-based output ordinals
after star expansion. A bare name selects a matching output before a same-named input. The initial
ORDER BY keys must cover the DISTINCT ON expressions in any order before a different expression
appears. Repeated keys count once. If ORDER BY ends after a partial match, the remaining group
keys complete the ordering with their defaults. A constant expression such as `1 + 1` still
participates in this check. DESC and NULL placement affect sorting and preserve key identity.
An explicit COLLATE participates in expression identity. A mismatch raises CS01074 at the first
offending ORDER BY expression during planning, including EXPLAIN.

Trailing ORDER BY keys select the representative. Equal keys use the grouping collation,
with NULL equal to NULL. With no ORDER BY the engine orders by the group keys and retains the
first input row among ties. A given plan and input have deterministic results. Callers who
need a particular representative must supply an ORDER BY that breaks ties.

The sort receives projected rows. A volatile select-list expression such as `nextval`
therefore runs for each sorted candidate, even for a duplicate or a group beyond LIMIT.
PostgreSQL can defer a volatile output independent of the keys until after its Unique
step. A matching ordered scan projects only the candidates it reads before early stop.

Cohesion shares its ORDER BY rules with DISTINCT ON. ASC defaults to NULLS FIRST and DESC to
NULLS LAST, the reverse of PostgreSQL. Bare nonnumeric literals can be constant keys and
nested scalar expressions may reference output aliases. PostgreSQL rejects bare noninteger
constants in this position and treats names inside scalar expressions as input names.
Both engines accept a bare name that several outputs share when all of them have the
same bound expression. Cohesion treats a signed
`+1` as output ordinal 1. PostgreSQL parses unary plus as an expression. When matching
keys, Cohesion retains explicit casts. For an INT column `k`, PostgreSQL matches
`k::INT` with `k`. Cohesion reports CS01074 because the spelled cast is a separate
key expression.
Cohesion locates a key mismatch in ORDER BY, while PostgreSQL locates the conflicting DISTINCT
ON expression. The dialect requires a select list after ALL, where PostgreSQL permits zero
columns. After plain DISTINCT a bare `on` or `all` can name a column, and `"on"(a)` calls
the named function. PostgreSQL reserves the two unquoted words. In `DISTINCT on(a) item`
the following item starts the select list, including a signed expression such as `+1`
or `-x`. Quote the function name to request a call with an implicit alias or arithmetic.
An explicit `AS` or a clause boundary after `on(a)` keeps the call interpretation.
`on(a) * x` keeps multiplication. Write `ON (a) *` or `ON (a) * AS x` for a wildcard.
An empty DISTINCT ON key list and combining DISTINCT ON with ALL are syntax errors.

## Ordering, output aliases and ordinals (#1024)

`ORDER BY` evaluates its keys before `OFFSET` and `LIMIT`, using the result of
grouping and `HAVING` when present. It accepts source columns, executable scalar
expressions, output aliases, and one-based select-list ordinals. These keys
compose with `DISTINCT`, pagination, the supported N-way joins, grouped
and ungrouped aggregates, and virtual system relations. Mixed ASC/DESC keys
compare from left to right. Each key accepts optional `NULLS FIRST` or `NULLS LAST`
after its ASC/DESC direction; explicit placement is independent of direction. When
omitted, NULL sorts first in ASC and last in DESC, preserving this dialect's default
(the opposite of PostgreSQL), matching the index DDL defaults above. Rows with
equal keys have no promised relative order; add a tie-breaking key for stable
paging. The same expression and column collation rules apply to aliases and
ordinals as to the values they reference.

**Name precedence** applies to both ORDER BY and DISTINCT ON. When the entire key
is an unqualified name, it first matches the result header case-insensitively
after `*` and `t.*` expansion. This includes explicit aliases, column names and
the names reported for other expressions, such as `count` or `column2`. With no
match, the name resolves against the input. Multiple matches select the first
output if all have the same bound expression, as in `SELECT x, x FROM t ORDER BY x`.
Different expressions make the name ambiguous (`CS01019`). Use an ordinal to
choose one output.

Inside a larger expression, an unqualified name still looks up explicit SELECT
aliases first, then input columns. Implicit output names do not participate.
Thus `SELECT age AS years FROM t ORDER BY years + 1` uses the projected age
even if `t` has a `years` column. Qualified names such as `t.years` always
refer to the source. Each projection binds in its own input scope, without
recursively resolving output aliases. Grouped queries retain their grouping
checks, aggregate arguments bind to their input, and inner SELECT bodies
resolve names in their own query scope.

**Ordinal syntax:** a standalone integer literal selects an output column after
wildcard expansion: `ORDER BY 1` uses the first output, and `ORDER BY 2 DESC`
uses the second in descending order. A leading `+` directly before the numeric
literal and parentheses around a literal are accepted. Zero, negative values,
values beyond the output width, and non-integer numeric literal syntax
(including `1.0`, `.5`, and `1e0`) are precise planning errors, even on empty
input. They are never executed as constant keys. In contrast, an expression
such as `ORDER BY 1 + 1` is evaluated normally as a constant, not ordinal 2;
use another ordering key when such an expression leaves every row tied.
Parameters and numeric literals inside larger expressions are values, not
output positions. DISTINCT ON accepts the same output ordinals. Standalone numeric
GROUP BY keys report `CK00001`; `GROUP BY 1 + 1` remains a constant grouping
expression. WHERE/HAVING predicates and LIMIT/OFFSET values retain their normal
expression meanings and never refer to select-list positions.

**NULL placement and composition (#1112):** aliases, ordinals, derived-table outputs,
combined set-operation results and aggregate input ordering share the same per-key
placement. `STRING_AGG(name, ',' ORDER BY x NULLS LAST)` and
`LISTAGG(name, ',') WITHIN GROUP (ORDER BY x NULLS LAST)` execute.
NULLS, FIRST and LAST stay unreserved identifiers; NULLS becomes a modifier only
when followed by FIRST/LAST after an ordering key. `ORDER BY a NULLS` and
`ORDER BY a NULLS MIDDLE` report CS00003. Rendering retains explicit placement,
including one equal to the default, and emits nothing for omitted placement.
NULLS remains quoted as an identifier; FIRST and LAST remain unquoted.
The grammar follows PostgreSQL `src/backend/parser/gram.y:8493-8495`; its explicit
placement binding is in `parse_clause.c:3508-3513`. Cohesion keeps its existing
default rather than PostgreSQL's direction default (`parse_clause.c:3503-3507`).
Supported correlated and uncorrelated scalar
subquery expressions, including projected scalar subquery aliases, and ordering
inside supported subqueries keep the same ordering rules. Alias names in
GROUP BY and HAVING remain outside the projection-alias binding scope; repeat
the source/grouping expression or aggregate there.

Phase 13's partial boundary is closed for the forms above: ungrouped aliases no
longer fail with an unknown-column error, and `ORDER BY 1 DESC` no longer returns
the unsorted scan. Execution and wire tests use deliberately scrambled values
whose required ordering differs from both insertion order and the actual scan.

## Renames and column defaults/nullability (#1122)

**ALTER COLUMN TYPE (#1447, SQ-A2).**
`ALTER TABLE t ALTER [COLUMN] c [SET DATA] TYPE type [COLLATE collation] [USING expression]`
executes inline under the table's exclusive lock. USING sees every column of the original row,
including qualified references to t; it cannot read another table or contain subqueries,
aggregates or window functions. Without USING the old column supplies the value. Both forms
require an assignment/implicit registry cast to the target; an explicit-only conversion such as
TEXT to INT requires `USING CAST(c AS INT)`. A bare string literal retains unknown-input
coercion. Target character length overflow refuses unless a written CAST permits truncation.
The declaration selects the target collation; omitted COLLATE uses the database default.
Nullability, keys and constraints remain. Integer identity targets retain the cursor, start and
increment. Domain/non-integer identity targets refuse. Start and allocated counter values must
fit the target integer range; unissued reservation tails are trimmed to it before publication
so the counter remains valid after reopen. Restart retains the existing reserved-value gap policy.

Array conversion follows the assignment rule at the element boundary, including
on empty tables. For example, `INTEGER[]` to `BIGINT[]` needs no USING.
`TEXT[]` to `INTEGER[]` needs `USING c::INTEGER[]`. An unavailable element
cast fails with CS02011. Missing assignment coercion uses CS02064. NULL arrays,
empty arrays, order and NULL elements survive an element cast. An invalid or
overflowing element aborts the statement and leaves the old rows and keys intact.
The scalar cast registry and element ranges apply. Array elements follow
PostgreSQL's conversion rules in several cases where scalar behavior differs. Conversion of
NUMERIC elements to integers rounds ties away from zero. Floating-point
elements round to the nearest even integer at a tie. BOOLEAN to TEXT uses
lowercase `true` and `false`. BOOLEAN[] and INTEGER[] require explicit casts
in both directions. Numeric and Boolean extraction is available from JSONB[]
with an explicit cast. JSON[] lacks these casts. Scalar CAST rules are unchanged.

A scalar never implicitly becomes a singleton array. Write
`ALTER TABLE t ALTER c TYPE INTEGER[] USING ARRAY[c]` to wrap the old value,
including NULL. For array input stored in TEXT, use `USING c::INTEGER[]`.
An array converts to TEXT without USING via its brace spelling. To extract one
element for a scalar column, write `USING c[1]`. A change to element type or
modifiers rewrites the column. The same ownership, dependent object, index,
constraint and atomic publication rules apply.

USING does not transform a default. Defaults must independently assignment-cast to the new type;
an incompatible default refuses even on an empty table (drop it before TYPE, then SET DEFAULT).
Numeric and Boolean defaults keep their original expression identity; unknown string literals
keep their resolved old identity. Immutable defaults validate eagerly and persist as canonical
literals, so repeated changes do not accumulate casts. A column without a default inherits the
target domain's default. Domain base modifiers use assignment overflow checks. Volatile defaults
retain per-insert evaluation and their original text and pinned calls; stable defaults also run
at INSERT time. TYPE recasts bind standard and application assignment casts, including DATE to
TIMESTAMP and TIMESTAMP to TIMESTAMPTZ. Immutable defaults freeze to literals and lose their pins.
Ordinary defaults keep their established evaluation behavior. CHAR defaults, including application
casts, keep assignment overflow/padding without a persisted explicit CAST. Immutable target-domain
defaults are checked even on an empty table. Existing CHECKs retain persisted-definition rules,
validate changed operand types against runtime comparison rules, and recheck converted rows.
LIKE keeps runtime text conversion for non-character operands. Domain and
NOT NULL failures also abort the whole operation. Every index is rebuilt; new uniqueness
collisions, including after a collation change, refuse. Incoming, outgoing and self foreign keys
must retain the engine's identical storage-type/collation compatibility and valid final keys.
Only FKs whose child or referenced columns include c are locked and revalidated; unrelated
FK neighbors remain writable and are not scanned. Affected adjacent tables are locked exclusively
during validation. Views depending on c refuse,
including a same-type USING expression; views reading only other columns retain their binding.

The shared #1265 rewrite copies live rows to a dense new owner and atomically publishes the
definition, indexes and catalog generation. A conversion/constraint failure or cancellation
before publication leaves the old table current. LockTimeout reports CS04044. Writers rebind
and report CS04006 only if their snapshot still requires a retired owner. Read-only snapshots
keep the original definition and owner. Cancellation after publication cannot undo the committed
result. Full-definition storage/scale/domain/
collation changes use the same rewrite; decision 49a's validation-only facet path remains.
Full definitions refuse CS05013 if the resulting default differs or collation changes without
an explicit COLLATE, including when the type requires a rewrite. TYPE without USING retains
the heap and index trees for same-storage, same-scale, same-domain and same-collation changes
whose length/precision widen or become unbounded, except CHAR width changes that can repad values.
Narrowing rewrites with assignment semantics: excess trailing spaces trim to the target VARCHAR
length, while non-space overflow refuses. Each rewrite chunk
evaluates USING, domains and CHECKs before entering the database-wide physical apply gate.
Failed builds expose their abandoned owner through pending reclamations until its pages are freed.
Full-definition identity-type changes retain their refusal; use explicit TYPE for integer identity conversion.

A single ALTER COLUMN TYPE publishes its replacement atomically. A script with several
such statements can stop between them. The schema add-on uses the same statement
boundaries. It can drop and re-add a foreign key around a change to both sides.

Current format 57 stores multi-record script receipts in kind 12 and one
registration per index in kind 3. Table extension 10
carries constraint timing and stored generation metadata. Posting indexes record the analyzer
descriptor. A different version reports CS06041 before any write. Compiled schemas use v14.
SQL format 27 introduced the per-column TYPE default-assignment flag in table extension 7; older files
refuse without an upgrade reader. Compiled-schema v8 was unchanged by SQ-A.
Compiled-schema v11 was unchanged by SQ-A3.
CS02064 names a missing assignment pathway for the value, USING result or default (42804).
Reference anchors: PostgreSQL tablecmds.c:14949-14998,15142-15199,15269-15304,15612-15624 and
utils/adt/varchar.c:620-648 in the local clone.

Each ALTER TABLE statement accepts one action. Rename/default/nullability forms are RENAME TO new_table, RENAME [COLUMN] old TO new,
and ALTER [COLUMN] c SET DEFAULT value, DROP DEFAULT, SET NOT NULL or DROP NOT NULL.
RENAME and TO remain contextual identifiers. Rename targets are unqualified and stay in the
same schema; SET SCHEMA, RENAME CONSTRAINT and action lists are excluded.
Existing names and read-only system relation names cannot be overwritten.
After the ownership check, a table name retained by a declared script object claim is refused with CS03302 naming
the script; historical targets are forward-only and cannot be silently rewritten.

Renames preserve object IDs, physical column ordinals, row versions and index trees. Index
column lists, primary keys, local and incoming/self-referencing FKs and CHECK definitions
change together in one catalog transaction. Generated constraint and index names stay unchanged.
CHECK rewriting parses stored text in the WHERE carrier at the persisted-definition ceiling,
including definitions created under a raised nesting limit. It replaces only column-reference
identifier tokens in its single-table scope;
strings, function names, type names and collations retain their meaning. Persisted DEFAULTs
have no column scope. A SQL function can read table columns inside a scalar query.
For a table with virtual columns, renaming the table or a column also rewrites
and rebinds dependent views and SQL query functions. On other tables a persisted
read still blocks the rename and names the dependent object (CS03302). INFORMATION_SCHEMA and COHESION_SCHEMA expose
the published names and facets immediately. A query using an old name reports an unknown object.

SET DEFAULT accepts the same literal and variable-free expression forms as
CREATE TABLE on this base. Function result types must satisfy INSERT assignment compatibility
(CS05013 naming the column, before any metadata change; PostgreSQL heap.c:3409). Literal
conversion and bounds are checked before publication; expression defaults also execute (#1121).
DROP DEFAULT re-inherits a domain default, and SET DEFAULT NULL persists an explicit NULL override
when the domain has a default (rewriteHandler.c:1305-1313; heap.c:2466-2475).
DROP DEFAULT affects later omitted-column writes. A NOT NULL
column without a default requires an explicit value. Neither action changes old rows: ADD
COLUMN freezes its missing value once, including NULL when it had no default. An old row still
reads that value after changing/dropping the insert default and after restart. Explicit stored
NULL stays NULL. Precision tightening and VARBINARY narrowing validate visible values, including a visible row
that still reads its frozen literal. Historical numeric/binary literals bind independently of current
precision/length bounds. A literal used by no visible row does not block tightening.
Newly appended defaults and later assignments must fit their declaration. Character assignment
retains its trimming/padding rules. TYPE can rewrite rows. The frozen value uses
the separate missing attribute model described by PostgreSQL
(src/backend/access/common/heaptuple.c:151-180) and column-default operation
(src/backend/commands/tablecmds.c:8201-8268).

SET NOT NULL scans current live rows under the Exclusive table lock, including synthesized
missing fields, and refuses a NULL naming the column without changing metadata. DROP NOT NULL
allows future NULL writes but refuses a primary-key column. SET/DROP DEFAULT and DROP NOT NULL
refuse identity columns with CS03025; PostgreSQL checks identity at tablecmds.c:7858-7863
and :8226-8233. A column already satisfying the requested facet still publishes an immutable
replacement, so queued DML retries consistently.

The target lock precedes incoming-child Exclusive locks sorted by ObjectId. Related DDL may
form a cycle; the existing lock manager aborts a victim and releases its locks so a retry succeeds.
DML bound before a same-name change binds the new definition after its lock wait;
a queued writer behind RENAME TO reports the old table does not exist. Lock-free SELECT planning
checks the DDL generation around table and index binding, including joins; an overlapping
publication discards the plan or binding error and retries before execution.
Name collisions report CS05013 naming the conflicting table or column; PK DROP NOT NULL
reports CS00003 naming the column. Every action retains
schema ownership checks and is refused with CS04003 inside an explicit transaction; that
failure leaves the transaction usable. SQL record-space format 17 and table extension 6 persist
the split. Earlier formats are refused; there is no compatibility reader or upgrade path.

## ADD COLUMN defaults, atomicity and MVCC (#1023)

`ALTER TABLE t ADD COLUMN extra INT DEFAULT 7` makes every preexisting row read
7 while preserving all original values. The backfill is **resolved at read time
from persisted catalog metadata**: a missing trailing field takes the added
column's frozen missing-value literal, captured at ADD COLUMN independently of its insert default. Existing row bytes and MVCC writer/deleter
stamps are unchanged. A stored NULL remains NULL; it is never mistaken for a
missing field. A later UPDATE writes the resulting full row normally.

Signed numeric defaults (`-1`, `- 1`, `-1.5e3`, `+7` and the BIGINT minimum)
and typed DATE/TIME/TIMESTAMP/TIMESTAMPTZ/INTERVAL/X/N literals use this same path.
A typed DEFAULT must match the column storage type; a mismatch fails planning before
mutation. `DEFAULT -'x'` parses and fails type validation at definition time.

A subsequent INSERT that omits the column uses its current insert default, which SET/DROP DEFAULT can change. Explicit NULL
is stored for nullable columns and rejected for NOT NULL columns. A nullable
addition with no default, or with `DEFAULT NULL`, yields NULL for old rows and
omitted inserts. On a populated table, NOT NULL requires a non-null default;
without one the statement fails. On an empty table, NOT NULL without a default
is allowed, and future inserts must supply a value. The emptiness check considers
current committed rows; historical row versions visible only to an older row
snapshot retain a missing NULL field when such an addition has no default.

Column defaults admit variable-free scalar expressions: arithmetic, unary signs, parentheses, function calls, niladic datetime forms and CAST. The top-level restricted grammar admits comparisons and IS [NOT] DISTINCT FROM (`DEFAULT 1 = 1` and `DEFAULT 1 IS DISTINCT FROM 2 NOT NULL` retain their expression and following constraint), and leaves NOT/AND/OR, truth tests, LIKE/IN and following column constraints unconsumed. Columns, parameters and aggregates are excluded. Subqueries receive the permanent DEFAULT refusal CS01076. Immutable expressions are evaluated at DDL time, including division-by-zero and conversion errors. Catalog open and table rebinds resolve DEFAULT trees without evaluating them; a changed function implementation fails only a write assigning its default. Stable and volatile defaults evaluate per assigned row, using the transaction-start clock. A call to a name outside the engine's catalog, executable profile and recognized-unsupported vocabulary fails
first, with `CS01016` and `Unknown function '<name>'.`,
and so does a call whose arguments its function does not accept, with `CS01006`
(`DEFAULT ABS(1, 2)`; see [Statement completeness](#statement-completeness-1068)),
and a parameter such as `:x` is a parse error. Defaults must
convert to the declared storage type and fit its bounds, including string length
and decimal precision/scale; invalid conversions and out-of-range defaults reject
before publication. `CREATE TABLE` applies the same check to every column
`DEFAULT` before it publishes the table (`INT DEFAULT 'abc'` fails the DDL, not
each later INSERT that omits the column). The assignment rules in
[Declared bounds on writes](#declared-bounds-on-writes-1418) apply: excess ASCII spaces
may be discarded, other excess characters report `CS02012`, and NUMERIC rounds
to its scale before checking precision (`CS02002`). The code still leads a
DEFAULT failure's message.
Approximate floating-point defaults use normal IEEE conversion rounding, but
nonfinite declaration results (literal, immutable expression, or stable ADD COLUMN missing value)
report CS02002; nonzero values that underflow to zero are rejected. Volatile DEFAULT
results follow ordinary per-row assignment, which permits NaN and infinities for DOUBLE.
Declaration validates storage type and bounds independently of NOT NULL. A NULL-producing
expression is legal on a NOT NULL column; an INSERT or UPDATE assigning it fails with
CS03024. ADD COLUMN accepts it on an empty table and rejects it against live rows.
`COLLATE` on an added string column controls its comparisons and indexes without
changing the bounded text, just as for CREATE TABLE.

Publication changes the complete table definition atomically after validation;
there is no row-rewrite phase to partially commit. A failed ADD COLUMN preserves
the previous schema, rows, and catalog state. The default survives catalog reopen,
so old-row reads recover the same values without any separate backfill journal.
Already bound plans keep their immutable table definition. Ordinary statements
planned after the change use the complete new definition, even in a transaction
whose older MVCC snapshot still selects earlier row versions; missing fields
resolve consistently from that statement's definition. Ordinary table schemas
are not pinned to BEGIN. The separate INFORMATION_SCHEMA snapshot contract below
is unchanged.

Table DDL remains self-committing and is rejected inside an explicit transaction with
`CS04003`. A later ROLLBACK cannot undo it. ALTER against a code-owned
table (`DatabaseObjectOwner.Schema`) remains refused unless performed by its
owning schema deployment.

## DROP COLUMN (#1241)

`ALTER TABLE t DROP COLUMN c` removes `c` from the table's definition: `SELECT *`,
INSERT without a column list, name resolution, the wire result header and the
system views no longer see it. It is refused, with nothing changed, for an unknown
column, a primary-key column, a column an index covers (drop the index first), a
column a foreign key, UNIQUE or CHECK constraint uses or references, and a table's
last column. A refusal for a constraint names it, a table-level CHECK that reads the
column included: "Column 'c' is referenced by constraint 'ck_t'. Drop the constraint
first."

The drop is **a catalog-only change**, as in PostgreSQL: the column's physical
position is marked dropped and no stored row is read or rewritten, so the statement
takes the same time on an empty table and a large one and holds up no other
table's writes. The dropped values stay in the rows that hold them, unreadable,
and the space returns as rows are updated and their old versions purged. Rows
written afterwards store a one-byte NULL in the dropped column's place when a
live column follows it, and nothing when none does, so each dropped column with
a live column after it lowers the largest row the table can store by one byte.
(PostgreSQL likewise keeps a null-bitmap bit for each dropped column in every
new row.) A crash at any point leaves either the
table as it was or the column dropped, with every value in its own column either
way. DDL stays self-committing (above).

Statements running beside the drop: a write or a join waits for it and then binds the
new definition. A single-table SELECT does not wait. Whichever definition it was
planned on, every value it returns is in its own column. One planned before the
drop still sees the dropped column, with the values of the rows its snapshot
sees; rows written after the drop are never visible to it, because a statement's
snapshot is taken before it is planned. Snapshots older than the drop keep
reading their rows, without the dropped column once a statement is planned on
the new definition.
Optional probe costing discards its estimates when the definition changes and retains
the original bound access path (#1740); it does not refuse that single-table SELECT.
Mutation and join execution keep their mandatory definition checks described above.

`ADD COLUMN` after a drop adds a new column, even under the dropped column's name:
existing rows read the new column's default (or NULL), never the dropped values.
`INFORMATION_SCHEMA.COLUMNS.ORDINAL_POSITION` numbers the live columns 1..n, so a
column behind a dropped one moves up by one, as the SQL standard specifies;
PostgreSQL instead reports its internal attribute number, with gaps. A table's
dropped positions are never reused; each one keeps five bytes in the table's
catalog definition, which is limited to one catalog record, so once a table has
dropped about 1,590 columns (fewer when its live columns are many or have long
names) ADD and DROP COLUMN on it are refused with a message that counts the
dropped columns. Only a new table starts without them: recreate the
table and copy its rows (`CREATE TABLE`, `INSERT ... SELECT`). PostgreSQL counts
dropped columns against its 1,600-column limit in the same way.

## Collation (#1025)

A text comparison uses the strongest collation supplied by either operand.
An expression `COLLATE` takes priority over a column declaration or subquery
value, which takes priority over the database default. Equal collations agree.
A declaration of `binary` has declared strength even in a binary database.
Nested overrides on a single operand resolve innermost first. A database
without a configured default uses `binary`.

Following PostgreSQL 16 [`parse_collate.c`](https://github.com/postgres/postgres/blob/REL_16_STABLE/src/backend/parser/parse_collate.c)
(#1660), different explicit collations conflict as soon as the operands
combine (`CS02100`, SQLSTATE 42P21). Different declared collations leave the
result indeterminate. A comparison or ordering that needs that collation
reports `CS02101` (42P22). Both errors name the collations and locate the second
input of a comparison. An explicit `COLLATE` on either operand or on an indeterminate
result supplies the missing choice. For `USING`, the diagnostic marks the name in
the list. For `NATURAL`, it marks the join clause. Both messages name the column.
Write the comparison with `ON` and apply `COLLATE` to either side.

For example, projecting `a.n || b.n`, `COALESCE(a.n, b.n)` or a `CASE` with
those alternatives is valid even when the columns disagree. Ordering,
grouping or deduplicating that result requires a collation. The two comparisons
in `v BETWEEN a.n AND b.n` resolve independently. A derived table, CTE or
view exposes an indeterminate output without a declaration, so the outer
query can use its default. These cases and the set operations below match
the PostgreSQL 16 reference cases for #1660.

Column metadata and the database default survive restart. The default
is established when the database is created and is fixed for its lifetime;
opening a populated database under a different default is rejected, because
existing index keys are encoded through the collation they inherited. There is
no session override.

```sql
CREATE TABLE people (name TEXT COLLATE case_insensitive UNIQUE);
SELECT name FROM people WHERE name = 'alice';
SELECT name FROM people WHERE name = 'Alice' COLLATE binary;
```

`binary` compares Unicode code points using unchanged UTF-8 bytes.
`case_insensitive` applies invariant Unicode simple case folding, then compares
UTF-8 bytes. `case_accent_insensitive` canonically decomposes Unicode text,
removes combining marks, applies the same fold, then compares UTF-8 bytes.
The folding and decomposition tables use pinned Unicode 17.0 data.
These transforms are culture-independent and do not use `CompareInfo`.
Collation changes comparison rules, never the stored or returned spelling.

`WHERE` comparisons, `LIKE`, `ORDER BY`, `GROUP BY`, `DISTINCT`, and `UNIQUE`
use the effective collation. Grouping and distinct keys use matching equality
and hash rules. A case-insensitive unique column rejects a second spelling that
folds to an existing key; its enforcing index uses the same transform. A seek
is eligible only when the predicate and index use matching, index-backed
collations. An explicit override that differs from the index uses a scan.

Unknown names (including `invariant`), culture-aware collations, user-defined `CREATE COLLATION`,
session overrides, and collation-aware full-text indexes report `CK00001` or
an explicit execution error. Full linguistic collation is deferred to #1026.
SQL defaults do not apply to Documents, Graph, Key-Value, or Blob comparisons.

## Table functions and VALUES in FROM

A SELECT can use a function or a parenthesized VALUES list in FROM or JOIN,
including inside a view, a subquery or an INSERT SELECT. Each source
accepts an optional table alias with or without AS. An optional untyped column
list after the alias renames columns from the left. Excess names report
`CS05013`. Names declared here fold to lower case unless double-quoted.

~~~sql
SELECT t.n, g.value, g.ordinality
FROM (VALUES (2), (0)) AS t(n)
LEFT JOIN generate_series(1, t.n) WITH ORDINALITY AS g(value) ON TRUE;
~~~

A function's arguments can read preceding items with or without the LATERAL
keyword. The [join scope rules](#joins-1019-1525) apply. A later item is out
of scope (`CS01015`), and a RIGHT or FULL join's right input cannot depend on
its left input (`CS01072`). Here the first outer row yields two pairs, numbered
1 and 2. The second yields one pair with NULL for both function columns.

**Function results** use the function name as their qualifier unless aliased.

| Result declaration | Default output names |
|---|---|
| `generate_series`, one-array `unnest`, `regexp_matches`, `regexp_split_to_table`, `SETOF` a scalar type | The table alias if present, otherwise the function name |
| `TABLE(...)` | The declared column names, even for one column |
| `SETOF record` | The names in the call's column definition list |

`WITH ORDINALITY` appends `ordinality`, a BIGINT starting at one for each
invocation. A column alias list can rename this column too.

A `SETOF record` call requires a typed column list, for example
`FROM labels() AS t(id INT, label TEXT)` or `FROM labels() AS (id INT, label TEXT)`.
The names must be distinct and the body's SELECT must supply the same number
of assignment-compatible columns. For ordinality, place the definition inside
a single-function ROWS FROM.

~~~sql
SELECT * FROM ROWS FROM (labels() AS (id INT, label TEXT))
  WITH ORDINALITY AS t(i, label, position);
~~~

A missing, duplicate or mismatched record definition, a typed list after
WITH ORDINALITY or a definition on a function with a known result reports
`CS01093`. Multiple functions in ROWS FROM report `CK00001`. Set-returning
calls in scalar expressions report `CS01094`, including in SELECT lists and
WHERE. The built-in FROM names are `generate_series`, `unnest`,
`regexp_matches` and `regexp_split_to_table`.
[JSON_TABLE](#json_table) uses its own FROM syntax. Creating a set-returning SQL
overload with one of these names gives `CS03301`. Scalar overloads with
the same names remain callable in expressions.

**Array expansion** uses `unnest(a [, b, ...])`. Each argument must be a
typed array (CS01095). A single array produces one row per element in
subscript order, including NULL elements. A NULL or empty array produces
no rows. Multiple arrays advance together to the longest length, padding
shorter, empty or NULL arrays with NULL. The default column names for
multiple inputs are all `unnest`. Supply column aliases to distinguish
them. Ordinality counts the combined rows.

~~~sql
SELECT t.id, u.x, u.y, u.n
FROM items AS t
LEFT JOIN LATERAL unnest(t.a, t.b) WITH ORDINALITY AS u(x,y,n) ON TRUE;
~~~

The left join retains an input with no output rows and gives it NULL
ordinality. Omitting LATERAL has the same effect. Use these scans directly
in FROM. ROWS FROM around an array or regex scan reports CK00001. The
single-function record syntax above remains available for SQL functions.

**Series** use `generate_series(start, stop [, step])`. For numbers, INT,
BIGINT and NUMERIC widen in that order across all supplied arguments. The
default step is positive one. TIMESTAMP requires an INTERVAL step in the
engine's fixed-duration range. An unsupported or ambiguous signature,
including all untyped NULLs, reports `CS01095`. Once resolved, any NULL
argument yields zero rows. A zero step reports `CS02091`.

The start and stop bounds are inclusive. A descending series requires a
negative step. A step pointing away from the stop yields zero rows. The
scan produces values on demand and stops at LIMIT when the consuming plan
can stop early. A plain count over an integer range can use the exact range
length. The integer calculation widens past BIGINT to avoid wraparound.
NUMERIC and TIMESTAMP use the engine's finite decimal and calendar ranges.
Infinity and NaN have no representation in these types. Reaching the stop
exactly ends the scan. An unrepresentable or rounded successor, or a count
outside BIGINT, reports `CS02092`.

**VALUES sources** use `FROM (VALUES (expr, ...), ...) [AS alias (names)]`.
Both the alias and the list of names are optional. Without renaming, the
columns are `column1`, `column2` and so on. Every row must have the same
nonzero width. Unequal widths and DEFAULT report `CS00003`. A reference
to a preceding FROM item requires explicit LATERAL (`CS01073` if omitted).
In a standalone `SELECT` or `VALUES` statement, `VALUES` can also supply a
query operand, including a scalar subquery, `IN`, `EXISTS`, a quantified
comparison or a set operation. It uses the same row source as
`SELECT * FROM (VALUES ...)`. This query syntax does not extend to `WITH`,
`EXPLAIN`, `COPY`, DDL or data modifications. `INSERT ... VALUES` and
`INSERT ... SELECT ... FROM (VALUES ...)` retain their own syntax. In the
latter form each source column resolves its type before assignment. To
insert enum labels from that source, cast at least one label in the column
to the enum type.

~~~sql
SELECT column1, column2 FROM (VALUES (NULL, 1), (NULL, 2.5));
~~~

The engine resolves each column across all rows. Untyped NULL and string
literals take the chosen type. If all expressions in that column are
unknown, it becomes TEXT. The example therefore returns TEXT and NUMERIC.
Incompatible categories report `CS02080`. Scalar subqueries retain their own
query scope. EXPLAIN names each source as a `FunctionScan` with the function
name or a `ValuesScan` with source `VALUES`.

## Joins (#1019, #1525)

FROM is a comma-separated list of join trees. Each item starts with a stored table,
registered INFORMATION_SCHEMA/COHESION_SCHEMA relation, view, aliased derived query,
table function, VALUES source or parenthesized join group, followed by any number of INNER
(including bare JOIN), LEFT [OUTER], RIGHT [OUTER], FULL [OUTER], or CROSS joins. Unless NATURAL supplies the keys,
INNER, LEFT, RIGHT and FULL require exactly one ON predicate or USING (column [, column ...]).
CROSS accepts neither. A missing required ON or USING reports CK00001. Malformed joins and CROSS with a condition fail
with an error and never execute as a product. Derived comma inputs execute.

The condition between two tables can stand in ON or in WHERE:

```sql
SELECT c.name, o.total
FROM orders o, customers c
WHERE o.customer = c.id AND c.city = 'Oslo';
```

A comma, CROSS JOIN and `ON TRUE` say which tables take part, not in which order they are read. The
engine reads them in the order that costs least and finds the rows of each table by an index, a hash
or a loop, as it does for a condition in ON. The rows are the same. Without ORDER BY they can come
in another order.

- A condition counts when it stands alone or below AND. Below OR it is only checked.
- An equality that may fail for a value, such as `UPPER(a.x) = UPPER(b.y)` or `a.x + 1 = b.y`, is
  checked for every pair of rows when it stands in WHERE. As the only condition of an ON it uses a
  hash.
- An INNER or CROSS step independent of the nullable side of a LEFT join can run before it.
  Parentheses preserve the meaning of an outer join, including which rows it extends.

`LATERAL (query) [AS] alias [(column, ...)]` can start a SELECT's FROM list,
follow a comma, or supply a join input. Its body sees its own tables first,
then earlier inputs of the same FROM level, then enclosing query levels.
A comma adds all completed join trees to that namespace. A join makes its left
subtree visible inside its right subtree. Thus a LATERAL body on the right of
a LEFT join can use both members of an unaliased left group. USING and NATURAL
expose one merged value per unqualified common name. The member qualifiers still
select their individual values. A group alias hides those member qualifiers.
A body nested inside another LATERAL body follows the same rules.

A later FROM item is outside scope (`CS01015`). A RIGHT or FULL join whose right
subtree reads the left subtree reports `CS01072` at the reference. An independent
right subtree follows the ordinary RIGHT or FULL rules. A derived body that needs
a sibling reference but lacks the keyword receives `CS01073`. The diagnostic hints
to mark the subquery with LATERAL when the intervening joins permit that reference.
Both binding diagnostics point to the reference.

Each outer row sets the referenced slots and runs the dependent body under the same
statement snapshot. A volatile call runs when evaluation reaches it. An independent
derived query materializes once per statement. A function scan streams its rows. A body that depends only on an enclosing
query re-evaluates per enclosing frame. ON tests each resulting pair. INNER and CROSS
produce no pair for an empty body. LEFT emits one null-extended row when the body
is empty or every pair fails ON. Each dependent loop keeps its written position.
EXPLAIN identifies LateralLoop and its outer references. EXPLAIN ANALYZE also counts
body executions and the inner rows produced before ON.

The loop charges retained inner rows to the statement grant for one outer row.
A failed reservation reports `CS05067`. The loop releases its inner reservation
before advancing and on error or cancellation. The body's sort, hash, aggregate
and window operators retain their own spill rules. INSERT SELECT uses the same grant.

SELECT bodies in views, CTEs, subqueries, compound operands, INSERT SELECT and
CREATE TABLE AS use this syntax. Derived bodies count toward the 32-level nesting
limit. Direct LATERAL sources in UPDATE FROM, DELETE USING and MERGE USING retain
`CK00001` at the keyword, including inside direct source join groups. A table name
used as the operand of LATERAL receives `CS00013` at the keyword.

PostgreSQL 16.15 supplied the recorded answers in `LateralPostgres16_15.tsv`.
The six recorded departures are the three direct mutation sources,
an omitted derived alias, a partial derived column-alias list and a bare column named
`lateral`. A derived query requires an alias and any column list must cover
the full output width. PostgreSQL permits an omitted alias and a shorter list.
Cohesion accepts `lateral` as a column, output alias, relation alias, or unambiguous
table name with or without double quotes. This includes CTE names, DDL and mutation
targets, and INSERT column lists. `FROM lateral AS t` names the table.
`FROM lateral t` treats `t` as the attempted LATERAL operand. Quote the table or use
AS for its alias. A quoted identifier always names an object and canonical view text
retains that quoting. PostgreSQL reserves the unquoted word in more positions while
allowing output labels and fields selected after a dot.

NATURAL precedes bare JOIN, INNER, or LEFT/RIGHT/FULL [OUTER] JOIN.
NATURAL CROSS JOIN is a syntax error (CS00003), as is an explicit ON or USING. Binding derives common
visible output names in left-input order, comparing identifiers without case, then uses
the ordinary USING type, collation, ordering and nullability rules. Repeated common names
on either side fail CS01015. An input column with a synthesized display name (such as
column1 for an unnamed CAST) also fails CS01015, naming the column and requesting an alias.
That provenance follows derived tables (including FROM-less correlated inputs), CTEs,
compound output names, views and both star forms;
an explicit alias or column-alias list clears it. A stored table column literally named
column1 is an authored identifier and remains valid. Existing wire-visible columnN names
are unchanged. Stored, derived, persisted-view and system inputs all participate.
A stored view with both authored and generated names can contain an explicit same-name
alias over a synthesized source. NATURAL JOIN treats that output as synthesized
(CS01015). Use a distinct alias or a derived query with an explicit column list.
Dropped columns are absent from the catalog output. PostgreSQL
src/backend/parser/parse_clause.c:1242-1274 supplies the common-name algorithm; unlike its
strcmp, Cohesion uses its case-insensitive identifier rule. Zero common names lower INNER
to CROSS; LEFT and RIGHT retain their join kind with ON TRUE, including null extension
and nullable metadata when the opposite input is empty (parse_clause.c:1408-1411).
FULL with no common names fails CS05070 under the executable FULL subset; PostgreSQL
returns the product there. PostgreSQL gram.y:14062-14086,14169-14172 excludes NATURAL CROSS.

Standalone SELECT list items t.* and schema.table.* expand that local input's own columns,
in declared order, including its physical columns hidden from unqualified * by USING.
Outer-extended inputs retain nullable metadata and NULL values, with their original types.
Aliases hide base names and schema qualifiers as for qualified scalar references; unknown
or ambiguous qualifiers fail CS01015 before reads. Expansion composes with other projections,
DISTINCT, ordering aliases/ordinals, windows, derived/view/system inputs and compound operands.
An alias on either star form is discarded, including in views and ORDER BY (PostgreSQL
parse_target.c:148-152). As in PostgreSQL, `SELECT b.* FROM a NATURAL LEFT JOIN b
ORDER BY x DESC NULLS LAST` sorts by the output `b.x`, including its null-extended
values. `ORDER BY x + 0` uses the merged input `x`.
A SELECT or RETURNING target list is limited to 1,664 entries after expansion; CS05097
(54011) names the limit and attempted count before retaining an oversized target list.
The parser also limits each syntactic target list to 1,664 entries, across all query bodies
and INSERT/UPDATE/DELETE/MERGE RETURNING. At entry 1,665 it reports one located CS05097,
abandons the remaining text without tokenizing it, places the lexer at EOF, and discards the partial
tree. Whole-text lexical/capability diagnostics are deferred until parsing completes and are
not built for that abandoned text; the lexer retains no tokens or input span after refusal.
Supported text sources cannot expand a star to zero columns: stored tables and views require
at least one live column, DROP COLUMN refuses the last, derived queries require a target,
and a FROM-less star fails CS05013. The syntactic bound counts every star independently of
its eventual width; binder checks still enforce expanded width for accepted syntax and ASTs.
The same limit covers derived/CTE bodies, compound operands and view expansion.
Grouped wildcard projections retain the existing CS05017 wildcard boundary. Row-valued uses,
including COUNT(t.*), remain CK00001. UPDATE FROM, DELETE USING and MERGE USING do not
accept a wildcard as a relation or scalar expression; SELECT bodies in those sources may
project qualified wildcards. Qualified RETURNING wildcards retain CK00001, as do direct
NATURAL mutation-source joins; ordinary RETURNING * and explicit qualified columns retain
their existing behavior. Direct LATERAL mutation sources also retain CK00001.

An aliased source group, UPDATE t SET v=1 FROM (a NATURAL JOIN b) AS j WHERE t.id=j.id,
executes through its derived SELECT, matching PostgreSQL. INSERT SELECT can end a NATURAL
join with ON CONFLICT; elsewhere a leftover ON is a syntax error. CROSS JOIN retains its
existing ON consumption and therefore still refuses that ON CONFLICT form.

CREATE VIEW freezes NATURAL into explicit USING names (or CROSS / LEFT or RIGHT ON TRUE)
and expands both wildcard forms through the existing text edits. Later ADD COLUMN cannot
add a join predicate or output column, including after reopen. PostgreSQL also deparses
NATURAL as USING (ruleutils.c:12782-12804) or an outer ON TRUE (:12814-12818); freezing
is not a departure. NATURAL is risky in an ad-hoc
query under schema change (PostgreSQL doc/src/sgml/queries.sgml:391-405); views avoid that risk.
The canonical audit of columns named natural and lateral retains the same quoting.
That change retained SQL format 37 and the wire contract. SqlNaturalJoinTests records independent,
hand-derived PostgreSQL-oracle rows, with the documented dialect departures.

JOIN binds more tightly than comma: in FROM a, b JOIN c ON ..., ON can see b and c,
but cannot see a. It also cannot reference a later input. Unknown/hidden qualifiers
and ambiguous columns report located CS01015 before rows are read; duplicate aliases
report CS01019. An explicit alias hides the base name in every join form and in DML.
New CHECK declarations likewise reject a qualifier that does not name the constrained table
or its schema with located CS01015, for CREATE TABLE, ADD CONSTRAINT and ADD COLUMN.
Bare column names, table.column and schema.table.column are valid. Previously persisted
CHECKs keep their original binding behavior when reopened. SqlQualifierConformanceTests
covers stored-table query clauses and the CHECK declaration/reopen contract (#1191).
PostgreSQL anchors: doc/src/sgml/queries.sgml:217-227 and
src/backend/parser/parse_clause.c:370-386 (the ON scope contains only its join inputs).

Unparenthesized joins associate left to right. Parentheses specify the association and
expose the group's constituent namespaces. An alias on a group hides those namespaces
and lowers to an aliased SELECT * derived relation, including optional complete column-alias
lists and the 32-level derived-query binding limit.
Groups may begin with an aliased derived query for INNER, LEFT, RIGHT, FULL or CROSS JOIN,
including nested groups. Their canonical text remains parseable when group aliases introduce
derived SELECTs, so CREATE VIEW and reopening the view preserve the same association.
The engine reads a RIGHT join as a LEFT join with its inputs exchanged. The written left
side becomes nullable. SELECT * and qualified references keep their written order, and a
RIGHT USING key takes the value on the right.

In `a LEFT JOIN (b JOIN c ON b.k = c.k) ON a.k = b.k`, the group can look up b by a.k
and c by b.k. If no complete pair matches a row of a, that row appears once with NULL
for every column of b and c. A WHERE condition on those columns tests the extended row.
The same rules apply to groups in UPDATE FROM, DELETE USING and MERGE USING.

FULL uses a hash join with both written inputs preserved. It requires a mandatory equality
between the two inputs. In SELECT a single equality may use typed expressions
that can fail or call an application function. Each operand must reference only
its own input. Compound conditions still require the non-throwing proof.
CS05070 refuses unsupported physical conditions before either input is read.
Inequality-only or OR-only conditions and subqueries are excluded. Safe merged
USING COALESCE keys and widening casts can join later inputs. A join that remains FULL
builds its written right input even when the left is empty. Each build row, including
NULL keys and duplicates, has a match flag. Only a TRUE ON condition marks it.
Unmatched rows from both sides receive NULL for all columns of the opposite subtree.
WHERE filters after null extension. EXPLAIN JoinStep names FullHashJoin and unmatched=both.
ANALYZE counts tested candidate pairs, excluding emitted unmatched rows. Retained hash rows,
match flags, nested builds and materialized SELECT results share StatementMemoryBudget
(default 64 MiB). Eligible builds can spill to temporary files. A statement that cannot fit
reports CS05067. Reservations unwind on success, failure and cancellation. Joined DML
also charges retained inputs, intermediate rows and associations.
PostgreSQL anchors: optimizer/path/joinrels.c:1157-1180, executor/nodeHashjoin.c:578-592,634-679,729-756.

For flat joins of up to 64 inputs the engine considers the same orders for inner equalities
in ON, USING and WHERE. Parentheses around INNER and CROSS joins allow the same choices.
The search orders the stored tables that can be joined independently of LEFT and derived
inputs. The other steps can follow in their relative order. The engine compares the whole
plan with the written order, including a possible swap of its first INNER or CROSS pair.
It can keep a short sequence of indexed lookups without a search.

A safe term of WHERE or a later INNER ON can rule out an unmatched row. For example,
`a LEFT JOIN b ON a.k = b.k WHERE b.k = 5` can run as INNER because the filter cannot be
TRUE when all columns of b are NULL. The ON of an outer join can do the same for joins
inside the side it extends. In a FULL join, a term that rules out NULLs on one side
keeps that side and allows null extension only on the other. Ruling out NULLs on both
sides makes the join INNER. These rules apply through chains of joins. EXPLAIN shows
the resulting join kind. Output nullability and which tables a SELECT can lock follow
the written joins. MERGE preserves the unmatched rows its actions require.

The merged key of `a FULL JOIN b USING(k)` is `COALESCE(a.k,b.k)`. Filtering it with
`WHERE k = 5` permits unmatched rows from either side. When the key types and comparison
collations agree, each input can use its own index to find rows with k equal to 5.

EXPLAIN shows `chosen_order` for all inputs. The search considers every order of a group
of up to eight tables (`exact_dp`) and uses a bounded search for more (`greedy_connected`).
`bound` indicates a retained bound plan. If a build exceeds statement memory before any
row is delivered, the engine can retry with a written plan or with loops. EXPLAIN ANALYZE
shows a restart in the written order as `WrittenOrder`.

Mandatory equalities must bind an
index-key prefix under the existing type and effective-collation rules. An index
probe rechecks the full ON. A computed hash join compares the saved operands and
checks the remaining ON terms. Otherwise the added input buffers once. System inputs
take no object lock and have no index path; all inputs share one statement catalog
image and MVCC snapshot. EXPLAIN shows each step's kind and access, including scans.

Proven non-throwing single-input WHERE conjuncts can select equality/range seeks and filter
before joining (#1521). EXPLAIN shows the driving IndexSeek and its bounds.
Compatible mandatory
equijoin equalities propagate constants across INNER inputs. LEFT keeps nullable-side
WHERE predicates after null extension; nullable-side ON predicates may filter before it.
Only predicates whose entire evaluation is proven unable to raise an error may move:
comparisons, IS [NOT] NULL, BETWEEN, IN and LIKE over columns, constants and supplied
parameters with compatible operand types and fixed collations (index-backed for text).
LIKE also requires a validated constant/parameter pattern and escape. A text predicate
over a derived input moves only when the engine finds no invalid Unicode text in the
derived inputs of the join, and never for the columns of JSON_TABLE or a LATERAL input.
Unknown column types provide no safety proof. Standard identity
and widening numeric casts qualify only without target modifiers; narrowing,
text-to-number, domain and application casts remain at their original level.
Predicate pushdown admits only text LENGTH/CHAR_LENGTH/CHARACTER_LENGTH and the six
captured transaction-clock forms. Immutable/Stable metadata alone does not prove safety.
A term of an INNER condition that may fail waits for the preceding joins that can discard
its rows. The engine can skip errors on rows that the query does not need. A volatile call,
a sequence, a subquery or a potentially failing equality between tables in ON prevents a
change of order.
Complete ON/WHERE residuals retain
NULL, duplicate-key and mixed-numeric comparison semantics, including scan fallback
when a planned index is detached or replaced.

For example, this query can start at the customer, find that customer's orders and then
find the lines of those orders by index.

```sql
SELECT l.*
FROM lines l
LEFT JOIN orders o ON o.id = l.order_id
LEFT JOIN customers c ON c.id = o.customer
WHERE c.name = 'Ada'
```

The comparison requires a customer, and the match with the customer requires an order.
With `WHERE c.name IS NULL` the query must also consider lines without a customer.

Only TRUE matches ON or the implicit USING equalities; FALSE and UNKNOWN do not.
LEFT supplies NULL for every right column when no candidate matches; RIGHT supplies NULL for every column of its written left subtree. A predicate in
ON preserves unmatched left rows; the same predicate in WHERE can remove them.
COUNT(*) counts the extended row while COUNT(right.column) ignores its NULL. All
join forms compose with grouping/HAVING, DISTINCT, ordering and LIMIT/OFFSET.
CROSS and comma multiply cardinalities; either empty input yields a typed empty
product. Row order without ORDER BY is unspecified.

USING requires each listed name exactly once on each input; missing, repeated or
ambiguous names fail binding with CS01015. Its equality uses ordinary ON collation
precedence, including column overrides. The merged output uses PostgreSQL's common-type
selection through implicit casts within the same type category. INT/DECIMAL produces DECIMAL
and INT/BIGINT produces BIGINT in either order, including arithmetic and function overloads.
LEFT preserves the coerced left value and its nullability; RIGHT preserves the coerced right value and its nullability. FULL uses COALESCE of both coerced inputs (left spelling wins on a match) and the equality collation for merged text. Its merged column is nonnullable only when both original inputs were nonnullable; both qualified sides become nullable. See PostgreSQL parse_clause.c:1739-1756. INNER prefers an unchanged input
of the common type when available. Length, precision and scale remain only when both input
types and modifiers agree; CHAR(3)/VARCHAR(10) clears the length. Qualified references retain
their own types and modifiers; right qualified references become nullable under LEFT and left qualified references become nullable under RIGHT.
Pairs with no common type fail planning with CS01015, even on empty inputs.
Identical domains retain their domain identity; differing domains or a domain/base pair
resolve through their base types (PostgreSQL parse_coerce.c:1360-1387).
Unqualified merged names are unambiguous; qualified left.id and right.id still bind.
SELECT * orders merged columns once, in USING order, then remaining left columns,
then remaining right columns. A later USING applies this rule to its accumulated
left output; comma items concatenate their outputs. ORDER BY aliases after `*` and
numeric ordinals count these visible output columns. PostgreSQL performs the same
USING name validation and output ordering at parse_clause.c:1322-1399,1460-1510,
common-type synthesis at parse_clause.c:1676-1733 and parse_coerce.c:1393-1437,
and modifier clearing at parse_coerce.c:1648-1678.

In-process pass-through metadata marks every null-supplying LEFT/RIGHT/FULL column nullable.
The existing wire header still carries name, type and length without nullability.
Binary delivery copies only selected retained outer/buffered-inner cells; the final
index inner is freshly decoded. Earlier indexed inputs retained by later steps are
copied on delivery, as are unmatched LEFT outer values used in multiple results.

Capability preflight skips advertised clauses and reports the first unadvertised
one. USING and LATERAL can precede a located refusal for FOR KEY SHARE. MERGE INTO ... USING
binds and explains. DELETE ... USING executes. CREATE INDEX ... USING accepts FULLTEXT and SPATIAL.

## MERGE syntax, binding and execution (#1715, SQ-M1/SQ-M2/SQ-M3)

```sql
MERGE INTO target [AS a] USING source [AS b] ON condition
WHEN MATCHED [AND condition] THEN UPDATE SET column = expression [, ...]
-- MATCHED also accepts DELETE or DO NOTHING
WHEN NOT MATCHED [BY TARGET] [AND condition] THEN INSERT [(column [, ...])]
    VALUES (expression [, ...])
-- NOT MATCHED also accepts INSERT DEFAULT VALUES or DO NOTHING
WHEN NOT MATCHED BY SOURCE [AND condition] THEN DELETE
-- BY SOURCE also accepts UPDATE SET ... or DO NOTHING
[RETURNING expression [AS name] [, ...]];
```

At least one WHEN is required. Clauses retain written order; the first qualifying clause
of a candidate's match kind selects its action. An unconditional clause, including DO
NOTHING, makes later clauses of the same kind unreachable (CS05071, at the complete later
WHEN clause). BY TARGET is the default
unmatched direction. INSERT takes one VALUES row or DEFAULT VALUES; whole-item DEFAULT and
existing identity policies apply. Target names must be unique and match the VALUES width.
Bare target/source aliases are also accepted. Sources use existing stored/system/view,
derived-query and joined-relation binding. Plain WITH-prefixed MERGE shares SELECT CTE
binding and reachable-only materialization (#1719). WITH RECURSIVE before MERGE is
refused at the RECURSIVE token with CK00001, including acyclic definitions, following
PostgreSQL `src/backend/parser/parse_merge.c:124-129`.
The UPDATE FROM source forms also bind in MERGE USING and survive canonical rendering,
including views, aliased derived queries and CROSS JOIN sources. A trailing source CROSS
JOIN leaves the following ON for MERGE. As direct mutation sources, VALUES relations, table functions, LATERAL,
NATURAL JOIN and aliasless derived queries retain UPDATE FROM's refusal codes.

ON and RETURNING see both sides. MATCHED predicates/values see both, BY TARGET sees only
source, and BY SOURCE sees only target. Aliases hide base names; destinations always name
target columns. Missing/ambiguous names, duplicate destinations, missing parameters,
non-Boolean predicates, aggregates and incompatible assignment types fail during binding,
including empty inputs. Assignment compatibility follows INSERT SELECT's implicit conversion
families; row-dependent conversion, bounds, nullability and domain checks belong to execution.
ON, WHEN and action values admit existing read subqueries; RETURNING subqueries retain
CK00001. Clause conditions and values run lazily, including subquery branches, only for
rows that reach that clause; values run only after its condition holds.
Source queries keep existing correlation/capability rules.

RETURNING supports merge_action(), a contextual zero-argument text expression available only
in this projection (CS01053 elsewhere; CS01006 for arguments/modifiers), including nested
scalar expressions. It is separate from the standalone executable-function profile. Bare *
expands target columns then visible source columns, preserving source USING merges;
qualified RETURNING wildcards retain CK00001. Source metadata includes absent-side nullability,
including merged USING outputs.
RETURNING emits one row per applied action and none for DO NOTHING. merge_action() yields
INSERT, UPDATE or DELETE. Target columns contain the new row for INSERT/UPDATE and the old
row for DELETE; source columns are NULL for BY SOURCE candidates.

EXPLAIN shows Merge, its join, ordered MergeAction children and RETURNING columns.
Clauses that write determine the join. MATCHED alone uses source INNER JOIN target.
BY TARGET uses source LEFT JOIN target. BY SOURCE uses target LEFT JOIN source.
Both unmatched directions require FULL and a safe mandatory hash equality with a
non-throwing ON proof (#1525). Other FULL predicates fail planning with CS05070,
including EXPLAIN. One-sided joins also accept ON predicates without an equality.

Each joined row selects its first true WHEN clause. A source row containing only
NULLs still counts as present. Only rows with a write survive selection. No write
starts until the join ends. WHEN filters are not pushed into ON because they select actions rather
than classify matches.

SQ-M2 executes all supported actions within one statement rollback bracket, including result
preparation before publication. Source association cursors drain before writes and row-lock
waits. Physical identity and explicit side-presence markers classify NULL-valued candidates.
A second modifying action on one physical target fails with CS05036, including DELETE;
extra matches that select DO NOTHING do not count. Competing INSERT keys use ordinary
uniqueness enforcement. Identity allocation, defaults, coercion, domain/CHECK validation,
referential actions and lock ordering reuse existing DML rules. Hash builds share the
statement memory grant and cancellation unwinds reservations and statement locks.
Plain EXPLAIN succeeds without writes; EXPLAIN ANALYZE stays SELECT-only.
SQ-M3 locks the latest version of a concurrently changed modifying target under ReadCommitted
and reevaluates the original ON predicate and ordered WHEN clauses against it, retaining the
original source. A broken match produces both unmatched directions; a deleted MATCHED target
produces BY TARGET only. BY SOURCE never becomes MATCHED and a concurrently deleted BY SOURCE
row disappears. A transaction at Snapshot retains a retryable serialization refusal with CS04064, and a
MERGE outside a transaction begins again. Competing INSERTs
use ordinary uniqueness enforcement. Independent action subqueries remain cached per statement;
scalar assignments reevaluate on a target recheck.

Immediate foreign keys see the composed final INSERT/UPDATE/DELETE rows, including overlapping CASCADE,
SET NULL and SET DEFAULT effects. A child moved away from a deleted parent survives. NO ACTION
allows a replacement parent key within the statement; RESTRICT refuses substitution. Children
moved to a deleted parent and then cascaded away retain locks on their old stored
parents through commit or rollback, so a concurrent parent delete waits before reading children.
Direct CHECK/domain and unique proposal failures remain errors even when a cascade would remove the
proposed row. RETURNING and affected counts describe direct actions before referential effects.
An UPDATE removed by a cascade still validates children of its old stored parent key against
the final state. In immediate mode, surviving old-key children refuse the whole statement with CS03039. Immediate
direct-proposal uniqueness takes precedence over final-state foreign-key failures and
NOT NULL, CHECK, domain or identity failures on SET NULL/DEFAULT rows, following PostgreSQL
executor/nodeModifyTable.c:2371-2383 and utils/adt/ri_triggers.c:887,923-955. A retained failure
performs no further parent-row locking, so a stale matched parent cannot mask the statement error.
CS04064 identifies actual target-version conflicts. Cascade snapshot crosschecks and matched-parent
version checks retain plain DML's CS04005 transaction-abort diagnostic, as do host-ended transactions
and abandoned lock owners. The
[referential action regression corpus](../../Assimalign.Cohesion.Database.Sql/tests/SqlMergeReferentialActionTests.cs)
pins these conditions and unchanged tables on refusal.
The [engine recheck corpus](../../Assimalign.Cohesion.Database.Sql/tests/SqlMergeConcurrencyTests.cs),
[final-state corpus](../../Assimalign.Cohesion.Database.Sql/tests/SqlMergeConstraintTests.cs),
[InMemory/TCP corpus](../../Assimalign.Cohesion.Database.Sql.Client/tests/SqlMergeWireTests.cs) and
[wire Snapshot corpus](../../Assimalign.Cohesion.Database.Sql.Client/tests/SqlMergeConcurrencyWireTests.cs)
exercise this contract. Wire BEGIN without options keeps its default Snapshot isolation; isolation options execute as specified above. No disk/protocol/result-frame
changes. Repeated modification and target rechecks follow PostgreSQL
executor/nodeModifyTable.c:3521-3551,3557-3744; NO ACTION substitution follows
utils/adt/ri_triggers.c:944-959.
Namespace/order rules follow PostgreSQL parser/parse_merge.c:52-99,138-178,247-285;
join preservation follows optimizer/prep/prepjointree.c:222-246 and FULL eligibility follows
optimizer/path/joinrels.c:1165-1179 in the local reference clone.

| Code | MERGE condition |
|---|---|
| CS01053 | merge_action() outside MERGE RETURNING |
| CS05036 | A second modifying action selects the same physical target |
| CS05070 | FULL association lacks a safe mandatory hash equality or complete ON safety proof |
| CS05071 | WHEN follows an unconditional clause of the same match kind |

## Catalog size limits

A single catalog payload can hold **8,076 encoded bytes**. The following limits
apply in SQL storage format 57. Name lengths, quoting, expressions and other
metadata affect encoded sizes.

| Metadata | How the catalog stores it | Limit from a single record |
|---|---|---|
| Index registrations | One record per index, including primary and unique keys | No database-wide count limit. |
| Tables and index descriptions | One definition per table and one description per index | 8,076 bytes per definition or description (CS05042). A table's columns and constraints share its definition. |
| Schemas, SQL functions, domains and enum types | One record per schema, overload or type | 8,076 bytes each (CS05042). All labels of a single enum share its type record. |
| Views | One record per view including dependencies | 8,076 bytes each (CS03033). |
| Sequences and identity columns | One definition and one reservation per sequence | 8,076 bytes per definition (CS03072). |
| Ownership and reclamation | Ownership is part of each owned definition. Each retired owner has a separate intent. | No separate list of owners or retired objects. |
| Declared scripts | One receipt per script, containing its object claims, statement targets and parameter types | One header plus ordered continuations, each at most 8,076 bytes. The script-set marker stores only a digest and generation. |

A script can create 200 tables under one name. As each statement commits,
its receipt records the new table and target. SQL adds continuation records
as needed. On reopen, Verify checks the completed receipt without replaying
the statements.

The database identity counter, DDL generation, format marker and default
collation store scalar values. None contains an object directory.

## Value comparison (#1029)

Predicates (`=`, `<>`, `<`, `<=`, `>`, `>=`, `BETWEEN`, `IN`, and join
conditions), `ORDER BY`, `DISTINCT`, `GROUP BY`, and `MIN`/`MAX` share one
non-null value comparator. NULL retains SQL three-valued predicate semantics;
grouping combines NULL keys. Ordering places NULL first ascending and last descending
by default; per-key NULLS FIRST/LAST overrides that placement independently of the
non-NULL value order.

`x BETWEEN a AND b` combines `x >= a` and `x <= b` with SQL AND. A false
comparison decides the result even when the other bound is NULL. For example,
`3 BETWEEN NULL AND 2` is false and its negation is true. A CHECK accepts an
unknown result. A WHERE clause or partial index includes only true results.
`BETWEEN SYMMETRIC` accepts either ordering of the bounds. With a NULL bound,
both `BETWEEN SYMMETRIC` and `NOT BETWEEN SYMMETRIC` return NULL. Each of its
three operands is evaluated once. An index gives it no range: it filters the
rows that the other predicates leave.

- **Binary:** unsigned byte-by-byte lexicographic order. The first differing
  byte decides; a proper prefix sorts before its extension. Equality requires
  identical content and length, including empty values; there is no padding.
- **Numerics:** signed integers and Decimal compare exactly. Float32 promotes
  exactly to Float64; floating pairs preserve their represented IEEE values
  across the entire finite range, including subnormals and adjacent doubles.
  A mixed exact/approximate comparison compares their exact represented values
  without rounding either operand. Thus `1d = 1m`, but `0.1d > 0.1m` (host
  notation), and the next double above `1d` is greater than `1m`.
  The previous decimal-first grouping conversion is **not** acceptable for
  equality: it collapsed adjacent doubles and underflowed tiny values. Refining
  those rounded mixed equalities is necessary for a transitive total order;
  existing exact equalities and sign/range ordering are retained. Numeric hashes
  agree with this equality, including across runtime numeric types.
- **IEEE extension:** all NaNs, regardless of sign or payload, compare equal
  to each other and less than every other non-null numeric value. In particular,
  `NaN = NaN` is TRUE and `NaN <> NaN` is FALSE. The numeric order is
  `NaN < -infinity < finite values < +infinity`; like-signed infinities are
  equal. Positive and negative zero are equal in predicates and form one
  DISTINCT/grouping class. Under ASC NULLS LAST the order is NaN, -infinity,
  finite values, +infinity, NULL; DESC NULLS FIRST reverses it. NaN is a value, not NULL. These deliberate rules
  apply to Float32, Float64, and mixed numeric comparisons.
- **Temporal values:** `TIMESTAMP` compares wall-clock ticks and ignores the
  host `DateTimeKind`; `TIMESTAMPTZ` compares instants and ignores the offset.
  See "Temporal value identity" below.
- **Other values:** strings use the effective collation; Boolean orders FALSE
  before TRUE. Supported same-type comparable values retain their runtime
  ordering. Incompatible type families raise a query error.

This implements an ISO/IEC 9075 subset for binary strings and approximate
numerics, with an explicit NaN/infinity extension rather than an SQL-standard
NaN claim. Bind binary/IEEE values as parameters or read stored columns; SQL
fractional/exponent literals still follow the exact Decimal literal contract,
and there are no NaN/infinity literals.
Floating range and equality predicates can supply index bounds. Both signs of zero have
one key. NaN equals itself and sorts below every other floating value. Comparisons between
exact and floating values retain the SQL comparer's precision at a range boundary.

## Timestamp normalization (#1110)

TIMESTAMP is a zone-less wall clock stored as DateTime with Kind Unspecified.
TIMESTAMPTZ (TIMESTAMP WITH TIME ZONE) is an instant stored as DateTimeOffset;
a literal without an offset means +00:00, and an explicit offset is retained.
There is no session time zone. Wherever TIMESTAMP meets TIMESTAMPTZ in a cast,
comparison or assignment, TIMESTAMP is read as UTC. Converting TIMESTAMPTZ to
TIMESTAMP, DATE or TIME uses its UTC wall clock; the resulting TIMESTAMP has
Kind Unspecified. INSERT and UPDATE apply the same rule to literals and parameters.
For example, assigning `TIMESTAMPTZ '2024-01-01 12:00:00+02:00'` to a TIMESTAMP
column stores 10:00 Unspecified. The reverse assignment uses offset +00:00.
A plain string compared to a temporal value remains a type error; use
`DATE '2024-01-01'` for a date comparison. CAST, datetime functions and expression
defaults use this normalization rule; key identity is specified below.

## Temporal value identity (#1099)

`TIMESTAMP` and `TIMESTAMPTZ` each have exactly one normalization rule.
Comparison (predicates, join conditions, `ORDER BY`, `DISTINCT`, `GROUP BY`,
`MIN`/`MAX`), index keys, seek bounds, and `UNIQUE`/`PRIMARY KEY` enforcement
with its key locks all follow it. A secondary-index seek, a primary-key seek and
a scan therefore return the same rows for every predicate.

| Type | Identity (compared, ordered and keyed by) | Not part of identity | Stored and returned |
|---|---|---|---|
| `TIMESTAMP` (`DateTime`) | Wall-clock ticks | `DateTimeKind` (`Unspecified`, `Utc`, `Local`) | Kind Unspecified |
| `TIMESTAMPTZ` (`DateTimeOffset`) | Instant (UTC ticks) | Offset | The written offset |

- `TIMESTAMP` is a timestamp without time zone. Values with equal ticks are equal
  whatever their kind, and no time-zone conversion happens: a `Local` 12:00, a
  `Utc` 12:00 and an `Unspecified` 12:00 are one value, ordered by those ticks.
  A `UNIQUE` or `PRIMARY KEY` column rejects equal ticks that differ only in
  kind.
- `TIMESTAMPTZ` compares by instant, as ISO/IEC 9075 specifies for `TIMESTAMP
  WITH TIME ZONE`: `12:00+00:00`, `15:00+03:00` and `06:30-05:30` are one value,
  and values order by instant, never by local wall-clock time. A `UNIQUE` or
  `PRIMARY KEY` column rejects the same instant at another offset.
- Rows return TIMESTAMP with Kind Unspecified and preserve the written TIMESTAMPTZ offset. Index keys hold only the identity, so updating a
  row to an equal value in another kind or offset does not collide with itself.
- `=`, `<`, `<=`, `>`, `>=` and `BETWEEN` on either type seek an applicable
  index (alone, or after an equality prefix of a composite key), and two-table
  joins on equal temporal types can use index assistance.
- Parameters keep their kind and offset across the wire protocol, so these
  rules hold identically in-process and through `SqlDatabaseServer` and
  `Sql.Client`.

**Indexes written before this rule.** The rule changes the on-disk key format:
data-storage format 3 (written through 10.0.0-preview.1) stored the kind and
the offset inside index keys, and format 4 does not. Format 5 (#1194) keeps
format 4's rows and key encoding but stores index trees in B-tree page format 2,
whose entries are ordered by key, entry reference and writer, so a format-4
database is refused too. Format 6 (#1241) keeps format 5's rows and index trees
but records each table's dropped-column positions in the catalog and decodes
rows through them, so a format-5 database is refused too. The engine has no
upgrade path (#1152). It refuses to
open a database on any format except 57 with an error that names
the database, the format it found and the format it supports. The engine checks
the catalog marker and index roots in Storage's recovered view before it writes
to the database. A format refusal leaves all three files byte-identical. B-tree
page format 4 is required. An unsupported tree format is refused with CK06101.
An established database
requires its format marker. Only a declaration can finish an interrupted creation.
Format 29 added owned-sequence metadata to format 28's shared sequence records and retained TYPE
default assignment coercion. Format 30 added foreign-key ON UPDATE metadata; new databases use
format 57, storing canonical JSONB values, structural index keys, foreign-key timing and per-index
owners and retaining partial predicates and directed keys and fencing SQL/JSON function spelling;
earlier files are refused. Recoverable table rewrite and dropped-ordinal compaction (#1265) reuse
its existing records and TRUNCATE publication contract. SqlDatabase.RewriteTableAsync is a C#
maintenance operation; it adds no SQL statement. Read-only snapshots read the original owner
and layout, under the names a statement binds, until they end. Writers replan if a table changes
during a lock wait. A fixed snapshot that still requires a retired owner for DML or a parent probe
gets CS04006, including after a parent rename.
Run the statement in a new transaction. Empty DML input, MATCH SIMPLE null keys and self-keys
satisfied by the same input do not probe a parent and do not trigger this refusal. Read-committed ON
CONFLICT checks its refreshed probe snapshot after arbitration. Format 26 fenced changed temporal
DEFAULT and frozen missing-value text (#1422). Format 25 admits distinct predicates, Boolean tests
and LIKE ESCAPE in persisted expressions and views; format 24 admits explicit NULL placement in
stored view bodies; earlier formats are refused at open, with no upgrade reader.

The catalog stores one kind-8 record for the SQL format marker.

## Arithmetic and numeric faults (#1069)

`+`, `-`, `*`, `/`, and `%` propagate NULL. For non-null operands the operand
families choose the computation:

| Operands | Computation | Result type |
|---|---|---|
| Both exact signed integers (`TINYINT`, `SMALLINT`, `INT`, `BIGINT`, integer literals) | 64-bit signed, overflow-checked | `Int64` |
| Any `DECIMAL`, `REAL`, or `DOUBLE` operand | Both operands promoted to `System.Decimal` | `Decimal` |

Integer `/` truncates toward zero and `%` takes the dividend's sign
(`-7 / 2 = -3`, `-7 % 3 = -1`). Narrower integers compute in BIGINT, so
`2147483647 + 1` is the exact BIGINT `2147483648`, not a fault. `x % -1` is 0
for every integer, including the BIGINT minimum. A REAL or DOUBLE operand enters
Decimal arithmetic by the digits it prints, its shortest round-trip text, as
`CAST` reads it: `CAST(0.1 AS DOUBLE PRECISION) + 0.2` is `0.3`. Digits past the
28th decimal place are rounded. A nonzero value that rounds to 0 there computes
as 0, so `@tiny + 1` is `1`. As a divisor it has no Decimal quotient and reports
`CS02002`, not a division by zero.

An arithmetic fault fails the statement. No operator result wraps, saturates, or
becomes NULL. A sign applied to a value that is not a number is a fault of the
same kind, with its own code:

| Code | ISO SQLSTATE | Raised when |
|---|---|---|
| `CS02001` | 22012, division by zero | The right operand of `/` or `%` is zero: integer, decimal, or approximate (either signed zero), whether it is a literal, column, computed value, or bound parameter. |
| `CS02002` | 22003, numeric value out of range | `ABS(x)` receives the minimum of any signed integer type. A BIGINT result leaves -9223372036854775808..9223372036854775807, including `-x` and `x / -1` for the minimum. A Decimal result exceeds `System.Decimal`. A REAL or DOUBLE operand in Decimal arithmetic is NaN, infinite, or beyond Decimal's range, or is a nonzero divisor below Decimal's smallest step. A numeric literal does not fit its type (see Literals). An exact `SUM` or `AVG` overflows, or two finite floating inputs to an addition produce infinity. A value does not fit the common type of `CASE`/`COALESCE` branches. A value does not fit the integer or `DECIMAL` column it is stored into. A NUMERIC/DECIMAL value exceeds its declared precision or cannot be represented exactly as `System.Decimal` in assignment, DEFAULT, a declared function result or CAST, after rounding to the declared scale when there is one. |
| `CS02003` | 42804, datatype mismatch | The operand of unary `+` or `-` is not a number: `+'abc'`, `-TRUE`, `+name` on a string column. Raised while planning when the operand's type is already known or the operand is a parameter bound to a non-number, so it fails over an empty table too, and while evaluating when only a row's value reveals it. See Signs under [Statement completeness](#statement-completeness-1068). |

The code leads the message, for example
`CS02001: Division by zero: the right operand of '/' is zero.` In process the
statement throws a `DatabaseException` with that message. Over the wire the server
reports `ExecutionFailure` with the same text, and the SQL client raises
`SqlClientException` with `Kind = ExecutionFailure` and `ConnectionUsable = true`.
An evaluation fault never terminates a session. That covers the coded faults above
and uncoded query errors raised while rows are evaluated, such as `ORDER BY` keys
the value order cannot compare (`Cannot compare values of types ...`).

- **Atomicity:** every expression of a DML statement, including CHECK
  constraints, is evaluated before its first write, so a faulting `INSERT`,
  `UPDATE`, `DELETE`, or `INSERT ... SELECT` applies nothing, not even rows
  evaluated before the faulting one. `ALTER TABLE ... ADD CONSTRAINT ... CHECK`
  that faults on an existing row publishes no constraint.
- **Transactions:** an auto-commit statement rolls back. Inside `BEGIN`, the fault
  follows the rule for any failed statement: the transaction stays active with its
  earlier statements' work, and both `COMMIT` and `ROLLBACK` remain available.
- **Evaluation point:** faults are raised where an expression is evaluated. A
  predicate over an empty table evaluates nothing and raises nothing. The one
  exception is `CS02003` for a sign whose operand type the plan already knows,
  or whose operand is a parameter bound to a non-number, which is raised while
  planning. A constant
  comparand that faults during index-seek planning is not used for the seek, and
  the scan faults on the first row that evaluates it. `LIMIT` and `OFFSET`
  expressions are evaluated when the relation starts and fault there.
- **Short-circuit:** `AND` and `OR` evaluate their left operand first and skip the
  right one when the left decides the result (`FALSE AND x`, `TRUE OR x`). A guard
  such as `d <> 0 AND x / d > 1` therefore never divides by zero; a guard written
  after the division, or a left operand that is NULL, does not protect it. A chain
  of terms (`a AND b AND c ...`, one node of any length since #1151) runs its terms
  first to last and stops at the first that decides the result, which is the order
  and the stopping point of the nested operators it replaces, so a guard anywhere
  before a division protects it. `CASE`
  evaluates only the selected branch, `COALESCE` stops at the first non-NULL
  argument, and `IN` stops at the first list value that matches. Every other
  operator and function evaluates all of its operands.
- **Store assignment:** a value an integer or `DECIMAL` column cannot hold, such as
  `UPDATE t SET i = i + 1` on an `INT` at 2147483647, reports `CS02002`
  (`value '2147483648' does not fit column 'i' of type Int32.`). A value that is not
  a number at all keeps the uncoded `Cannot convert value ...` error, and a REAL
  column stores a finite DOUBLE beyond REAL's range as an infinity.
- **CAST:** arithmetic inside a CAST operand keeps its own code
  (`CAST(1 / 0 AS INT)` reports `CS02001`). NUMERIC modifier overflow, or a built-in
  text-to-NUMERIC result that cannot fit `System.Decimal` exactly after any declared-scale
  rounding, reports `CS02002`. Other source conversion failures keep
  their `CAST ... failed` message under the conversion contract below.

## Pagination (#1107)

After ORDER BY, SELECT accepts PostgreSQL `LIMIT n OFFSET m` or `OFFSET m LIMIT n`,
or ISO `[OFFSET m [ROW|ROWS]] FETCH {FIRST|NEXT} [n] {ROW|ROWS} ONLY`.
OFFSET alone accepts an optional ROW or ROWS suffix. FETCH defaults to one row when
its count is omitted; FIRST and NEXT, and ROW and ROWS, have identical semantics.
FIRST remains contextual and unreserved.

FETCH counts follow PostgreSQL's primary-expression (`c_expr`) or signed numeric
constant grammar: bare `1+1` receives CS00003, while `(1+1)` is accepted and renders
as `(1 + 1)`. Names, parameters, function calls and CASE expressions are primary
expressions; signs on other operands and infix operators require parentheses.

The D1 SQL Server lexical aliases are `SELECT [quantifier] TOP (expression) ...` and
`SELECT [quantifier] TOP n ...`. The SELECT quantifier is optional and precedes TOP. Unparenthesized TOP consumes exactly one integer
literal or parameter token; a signed count or other expression requires parentheses.
TOP applies after ordering, grouping/HAVING and DISTINCT, as every row-limit spelling does.
Without ORDER BY, the count still applies but the choice of rows has no ordering guarantee.

Each SELECT accepts one limit spelling and one OFFSET. LIMIT and OFFSET can appear in
either order, including PostgreSQL FETCH before OFFSET; rendering uses ISO OFFSET before FETCH. LIMIT with FETCH, TOP with LIMIT/OFFSET/FETCH,
duplicate limits/offsets, or FETCH without ONLY receive CS00003. PERCENT, WITH TIES
and INSERT/UPDATE/DELETE TOP receive CK00001 naming the form. TOP cannot mask a later unsupported clause, and WITH TIES never becomes a CTE diagnostic.

These spellings execute at every accepted SELECT position: scalar, IN and EXISTS
children, derived/CTE bodies and INSERT SELECT sources, retaining the existing
ordinary derived-output ordering rules. A scalar count query can read tables in its own FROM
clause. References to the paginated query or its ancestors report CS01005 during binding.
Each execution of the paginated relation initializes its count once, including each execution
for a new outer row. The validator accepts nonnegative TINYINT, SMALLINT, INT and BIGINT
values. NULL, negative values and every other result type report CS02018 naming the written
clause. In an unused CTE, binding rejects a noninteger count type without executing the
count expression. PostgreSQL 16 treats NULL as no limit or zero offset and admits references above the
paginated level. See `parse_clause.c:1875-1929` and `nodeLimit.c:354-402`. SqlSelectExpression.LimitSyntaxKind
records Limit, Fetch or Top (null without a limit). Canonical rendering preserves that
family: LIMIT before OFFSET, FETCH FIRST n ROWS ONLY, and TOP (n).
PERCENT and TIES remain ordinary identifiers outside paging suffixes; canonical
rendering quotes those names. Data-storage format 19 fences earlier persisted
spellings; older databases are refused without an upgrade path.

PostgreSQL's local reference grammar accepts both LIMIT/OFFSET orders at
`src/backend/parser/gram.y:13537-13558`, FETCH's default count at `:13623-13631`,
and OFFSET's ROW/ROWS suffix at `:13652-13658`. The ISO features measured here are
F857/F858/F860 and F861/F862/F865; FETCH count grammar is at `:13674-13696`.
F866 (PERCENT) and F867 (WITH TIES) remain excluded.

`LIMIT`, `FETCH`, `TOP` and `OFFSET` accept nonnegative integer counts through
`9223372036854775807` (`Int64.MaxValue`). After ordering and `DISTINCT`, `OFFSET`
discards that many rows and `LIMIT` keeps at most that many of the remaining rows.
A limit greater than the result size keeps every remaining row; an offset at or
beyond the result size returns no rows. These rules apply to stored tables,
N-way joins, virtual system relations and grouped queries, in process and
over the SQL wire protocol (#1100). Negative and non-integer counts retain the
`<clause> requires a non-negative integer.`
diagnostics.

For non-DISTINCT queries without ORDER BY, a scan or join stops at OFFSET + LIMIT
qualifying rows in plan order. WHERE runs before the select list, and OFFSET discards
projected rows. This also applies to correlated subqueries. An unordered scalar subquery
fails at its second result row. Without ORDER BY, a different plan can return a different
page. An unvisited row raises no error and calls no function.

An unordered DISTINCT counts different rows, keeping the first occurrence of each. A
DISTINCT that writes partitions to temporary files reads the remaining input. An unordered
UNION ALL asks each operand for at most the rows it still needs. UNION can skip subsequent
operands after enough different rows. INTERSECT and EXCEPT need both operands. A hash
build, a derived table, a view or a WITH relation can require a complete input. So can hash
grouping, global aggregates and windows. Consecutive groups can fill the page during the
read. The engine can read the first row of the next group to find the boundary. HAVING
counts only accepted groups towards OFFSET and LIMIT.

LIMIT 0 checks the counts and returns an empty result without reading rows, taking row
locks or evaluating predicates, projections, grouping or ordering keys. A zero literal
or parameter also skips WITH relations. A negative OFFSET is an error even with LIMIT 0.

Non-DISTINCT ORDER BY with a positive LIMIT and fixed ordering collations retains only
the best OFFSET + LIMIT rows, with stable input order for ties and the same collation and
NULL placement as a full sort. Deferred collations use a full sort and the last qualifying
row's resolved collations. Ordered index access can supply the order directly. Eligible
root sorts can spill as described above.

For ordinary SELECT ordering without output-alias or ordinal dependencies, nonvolatile
projections and keys evaluate together in input order, projection first. Independent
volatile projections use a full sort. Keys evaluate in input order and projections
evaluate in sorted order before pagination. When ordering references outputs, projections
evaluate once per input before keys. Grouped and correlated projections evaluate before
sorting. A join or unordered DISTINCT stops at the first failure it encounters.

## INSERT VALUES and counts have no column scope (#1165)

Each INSERT VALUES expression runs once for its row. Each count runs once per execution of its
relation. Both positions accept literals, parameters, scalar functions and scalar subqueries.
The containing expression has no input columns. A child query can bind its own FROM items.
A reference that would need the INSERT target or the paginated input fails while binding.

```text
CS01005: Column reference 'id' is not allowed in INSERT ... VALUES, which has no columns in scope. Use literals, parameters and expressions over them, or INSERT ... SELECT to read values from a table.
```

For a count the clause is `LIMIT`, `OFFSET`, `FETCH` or `TOP` and the message ends after
"expressions over them.". Every row is checked before the first is written, so
`VALUES (1, 1), (2, id)` inserts nothing. In process the statement throws a
`DatabaseException` with that message; over the wire it is `ExecutionFailure` with
the same text, the session stays ready, and an explicit transaction stays active.
`INSERT INTO u (id, a) VALUES (id, 1)` used to resolve `id` against the target table
and fail during evaluation with a runtime error that ended a wire session with
`Internal`. A count with a column reference reported `Unknown column` without a
code, or, inside a subquery, came back as an error result carrying `CK00001`'s
correlated-subquery diagnosis instead of throwing (`ExecutionFailure` on the wire
either way). A count also refuses a reference to any enclosing query's columns. An explicit outer qualifier there, as in
`(SELECT id FROM w LIMIT v.a)`, parses and fails while planning with `CS01005`,
just like a reference to a column of the paginated input. A scalar query in VALUES reads its own tables.

The same clauses reject an aggregate (`Aggregate functions are not allowed in
INSERT ... VALUES.`, and likewise for `LIMIT` and `OFFSET`) and a bare `*` (`'*' is
not allowed in INSERT ... VALUES.`, likewise for `LIMIT` and `OFFSET`, where it used
to report `Expression 'SqlStarExpression' is not supported by the executor yet.`)
while planning, and a sign over an operand the plan already knows is not a number
reports `CS02003` there too. A column reference is reported first, so
`VALUES (SUM(a))` and `VALUES (-a)` name the column.

`DEFAULT` as a whole VALUES item uses the target column's catalog default, exactly
like omitting that column. Without a default it supplies NULL, subject to NOT NULL.
Explicit NULL remains NULL even when the column has a default. Reordered column lists
and mixed multi-row lists map each DEFAULT to its own target column.
`INSERT INTO t DEFAULT VALUES` inserts exactly one row with every column omitted.
The optional column-list form, `INSERT INTO t (a) DEFAULT VALUES`, has the same effect;
listed columns must still exist and must not repeat. `UPDATE t SET c = DEFAULT`
uses the same column-default path for each matching row. All constraints apply before
the statement publishes any writes, and both session requests and the SQL wire use
these rules. Existing stored function-call defaults retain their per-assignment
evaluation; DEFAULT declaration expressions follow the #1121 contract.

DEFAULT is contextually typed syntax, not a scalar operand: `VALUES (DEFAULT + 1)`,
`VALUES (COALESCE(DEFAULT, 1))`, `VALUES ((DEFAULT))` and `SET c = 1 + DEFAULT`
report CS00003. Bare DEFAULT in any scalar position also reports CS00003, including
SELECT lists, WHERE, function arguments, operator operands and INSERT ... SELECT.
It never binds to a column named `"DEFAULT"`; the quoted spelling still binds.
Qualified names `t.default` and `t."default"` are column references, including in SET
and VALUES expressions (the latter still have no columns in scope at binding).
Quoted identifiers, string literals and comments containing the word are unaffected.
PostgreSQL rejects scalar DEFAULT in `src/backend/parser/parse_expr.c:310-316` and
permits keyword field labels through `gram.y:17325-17329,17716,18042-18047`.
PostgreSQL represents the keyword as `SetToDefault`
(`src/backend/parser/gram.y:15788-15804`) and allows it directly in INSERT values and
UPDATE sources (`src/backend/parser/parse_target.c:85-92,263-272`); DEFAULT VALUES
has no SELECT source (`gram.y:12559-12565`). Its optional-column-list grammar does
not include DEFAULT VALUES; accepting that combination here follows #1193's explicit
column-list requirement. These DEFAULT forms add no named clause (+0); see the [statement matrix](#statement-matrix).

`CURRENT_DATE`, `CURRENT_TIME`, `CURRENT_TIMESTAMP`, `LOCALTIME` and `LOCALTIMESTAMP`
parse as niladic function nodes and execute using the transaction-start clock (#1120).
`NOW()` executes with the same clock. Quoted datetime names and qualified references
remain column references and receive `CS01005` in these clauses.

Repeated UPDATE SET targets fail planning with CS01019, even when no row matches;
DEFAULT counts as an assignment. PRIMARY KEY, UNIQUE and FOREIGN KEY child and referenced column lists
must not repeat a column (case-insensitive); CREATE TABLE and ALTER TABLE ADD CONSTRAINT
report CS01019 naming the column and constraint. A table may declare one PRIMARY KEY:
a second inline or table declaration, or ALTER ADD CONSTRAINT / ADD COLUMN PRIMARY KEY over an existing key, reports
CS01019 naming the constraint and table. Repeated PRIMARY KEY clauses on one column
also fail, including ADD COLUMN. Composite keys remain supported. The live
SqlInvalidStatementConformanceTests corpus exercises these refusals in process and over the wire.
CREATE TABLE IF NOT EXISTS succeeds without validating key declarations when the table already
exists and leaves it unchanged, matching PostgreSQL parse_utilcmd.c:202 (without its NOTICE).
Refusing repeated FOREIGN KEY child columns is stricter than PostgreSQL.

`ALTER TABLE t DROP CONSTRAINT name` drops a primary key (#2266). The key and its index go in
one catalog commit, so after a crash the table has its old key or none. The key's columns stay
NOT NULL, as in PostgreSQL; `ALTER COLUMN c DROP NOT NULL` removes that afterwards. A foreign
key whose referenced columns are the key's, on another table or on the table itself, refuses
the drop with CS03056, and the message names the foreign key and its table. DROP INDEX and
DROP CONSTRAINT on a unique index that a foreign key uses give the same message. The refusal
stands even when another unique index covers the same columns. DROP INDEX on a primary key's
index stays refused with CS03056, and the message names the DROP CONSTRAINT statement. A new
primary key can be added afterwards, on other columns or under the old name. Statements bound
after the drop do not use the key: ON CONFLICT without a target arbitrates on the remaining
unique indexes, and a cached plan binds again. CASCADE or RESTRICT after the constraint name is
a syntax error (CS00003).

## Grouping and aggregate functions (#1020)

### Aggregate FILTER and Boolean/statistical functions (#1720, SQ-H1)

Every catalog aggregate, including application aggregates, accepts `FILTER (WHERE condition)`
after the call (after WITHIN GROUP for LISTAGG). Only TRUE admits a row; FALSE and NULL
reject it before any argument, coercion, input ordering key, DISTINCT tuple or transition is
evaluated. This includes correlated and independent argument subqueries. Independent children
inside the filtered call are evaluated on first demand and cached for the statement.
FILTER works with default/ALL/DISTINCT calls, COUNT(*), ordered STRING_AGG/LISTAGG,
GROUP BY, HAVING and ORDER BY. Different conditions retain independent aggregate states.
In plain grouping and grouping sets (#1763), separate aggregate occurrences with a volatile
argument, FILTER condition or inner ORDER BY key (including WITHIN GROUP) retain independent
states. This includes SELECT duplicates, every HAVING occurrence and aggregates nested inside a
larger unmatched key. A whole query ORDER BY key or whole window PARTITION BY / ORDER BY key,
inline or named, that is structurally equal (SameGroupExpression) to a select-list expression
or an earlier whole key reuses that occurrence's aggregate results, even with volatile inputs.
PostgreSQL matches those whole keys during parsing, before aggregate sharing runs
(parser/parse_clause.c:2205-2206,2815-2826; parser/parse_agg.c:1103-1112);
optimizer/prep/prepagg.c:387-389 refuses sharing for the remaining volatile occurrences.
ORDER BY aliases and ordinals still read completed outputs; scalar output evaluation is unchanged.
Stable and Immutable inputs retain sharing everywhere. A cast itself is not a volatile input because
SqlCast declares no volatility; the partial-index path instead refuses reachable application casts
for that reason (Assimalign.Cohesion.Database.Sql/src/Internal/Binding/SqlPartialIndexPredicate.cs:224-226;
partial indexes above).
Separate child-query occurrences never share aggregate states: by PostgreSQL prepagg.c time
each child query is a separate SubPlan, so equal() fails (optimizer/plan/planner.c:1475-1477,1880-1881;
optimizer/prep/prepagg.c:416). Equal complete child queries still match inside a whole key before
that refusal applies. Window calls retain separate aggregates even when they share a sort;
equal whole window keys reuse aggregate slots and allow the windows and sort prefixes to merge.

A key naming an output alias never matches. Child-query bodies and window expressions compare by
spelling, so `t.id` against `id` stays independent. PostgreSQL compares child queries and a window
call's arguments as analyzed trees and matches them; it compares an inline OVER clause as written
(parse_agg.c:1103-1107), so those stay independent there too.
A matched key's independent child query still runs once under eager statement preparation and its
value is unread, so the key's child can advance a sequence that PostgreSQL leaves alone. The rule covers
aggregates only: a window function's own volatile input in a whole ORDER BY window expression evaluates
per window call.

The FILTER condition binds over input columns and may reference enclosing columns or contain
subqueries. An aggregate or GROUPING local to a child SELECT is legal. A same-level
aggregate anywhere in FILTER fails with CS05073 (42803), and GROUPING with CS05074
(42803). Both codes apply to a window aggregate's FILTER on plain GROUP BY and on
ROLLUP, CUBE and GROUPING SETS, including calls inside a subquery that belong to
the window's query level. Other outer-only aggregates report CK00001.
FILTER on a scalar call fails with CS05072 (42809) and a non-Boolean condition with
CS02003 (42804). Window calls inside a plain aggregate's FILTER fail with CS05076.
Inside a window aggregate's FILTER they fail with CS05077 (both 42P20).
FILTER on a window aggregate executes with the same predicate-first rule.
EXPLAIN reports `filtered_aggregates=N` on a grouping node only when N is nonzero.

| Aggregate | Non-NULL input and result |
|---|---|
| BOOL_AND / EVERY | Boolean input; TRUE exactly when every non-NULL value is TRUE. EVERY aliases BOOL_AND. |
| BOOL_OR | Boolean input; TRUE when any non-NULL value is TRUE. |
| STDDEV / STDDEV_SAMP | Numeric input; sample standard deviation. STDDEV aliases STDDEV_SAMP. |
| VARIANCE / VAR_SAMP | Numeric input; sample variance. VARIANCE aliases VAR_SAMP. |
| STDDEV_POP / VAR_POP | Numeric input; population standard deviation / variance. |

All nine names ignore NULL arguments and return NULL for empty/all-NULL input. Boolean
results are nullable Boolean. Sample statistics return NULL for one value; population
statistics return zero for one finite value. Signed integer and Decimal inputs return nullable
Decimal (`numeric`); Real and Double inputs return nullable Float64 (`double precision`).
An untyped NULL statistical argument resolves to Double. Other argument types fail with
CS01006. Each CASE/COALESCE node within a statistical input converts to its own numeric
common type before its enclosing expression, DISTINCT and accumulation, including REAL
rounding before an outer widening to Double. This also applies through NULLIF, casts and
arithmetic; NULLIF takes its normalized first operand's type. Ordinary scalar alternatives
also convert at each boundary (#1788). Integer/Decimal
transitions accumulate exact scaled sums and squares, avoiding
intermediate overflow and double rounding even near BIGINT and Decimal limits. The final
result uses the engine's existing 96-bit Decimal domain, choosing up to 28 fractional digits
and rounding midpoint ties away from zero; a final value outside that domain is CS02002.
Standard deviation rounds the root of the exact rational variance directly. This preserves
representable roots even when the variance rounds to zero. Floating transitions follow
PostgreSQL's Youngs-Cramer calculation: nonfinite inputs yield NaN when a result is defined;
finite-input overflow is CS02002. No arbitrary-precision numeric result type is added.

References: PostgreSQL execExpr.c:3719-3740; parse_func.c:339-348; parse_agg.c:420-422,941-943;
pg_aggregate.dat:335-363,448-477,523-533; float.c:3090-3142; numeric.c:6060-6139,11683-11758;
pg_type.dat:225-226 and parse_func.c:1284-1360 (preferred Double for an untyped NULL);
parse_expr.c:1740-1768,2244-2257 and parse_coerce.c:1346-1456 (CASE/COALESCE common types
and conversions at each node, CASE ELSE first).

### Ordinary grouping and aggregate inputs

An index on (day, store) can supply consecutive groups for GROUP BY store, day. A group
can also include columns determined by its keys. The rows of one non-NULL unique key of
a join's first table stay together. When the input supplies the group order, the engine
can finish one group at a time. An aggregate such as COUNT(DISTINCT x) can skip adjacent
duplicates when x is fixed within the group or follows its keys in the read order.

Grouping is a separate execution stage over a stored table, a virtual system
relation, or supported N-way INNER/LEFT/RIGHT/FULL/CROSS/comma joins. `WHERE` first filters
individual input rows. `GROUP BY` then forms one row per distinct tuple of one
or more scalar expressions. Aggregate functions consume the surviving rows in
each group; `HAVING` filters the completed groups and retains only TRUE results.
`ORDER BY`, `LIMIT`, and `OFFSET` operate on the resulting groups. This order
applies equally through `SqlDatabaseServer` and the SQL client.

`COUNT(*)`, `COUNT(expr)`, `SUM(expr)`, `AVG(expr)`, `MIN(expr)`, and `MAX(expr)`
work with and without `GROUP BY`, including multiple aggregate projections and
scalar expressions containing aggregate results. A column reference outside
an aggregate must be a grouping expression, or part of an expression derived
from grouped columns. An ungrouped source column in a projection, `HAVING`, or
`ORDER BY` is a planning error, even when the input is empty; the executor never
chooses an arbitrary row's value. Aggregate arguments cannot contain another
aggregate, and aggregates cannot occur in `WHERE`, `JOIN ... ON`, or `GROUP BY`.

Repeated scalar-subquery, EXISTS and ANY/SOME/ALL grouping expressions may appear in SELECT,
HAVING and ORDER BY. They reuse the group value when the complete query bodies are structurally
identical in the same scope, including identical correlations, and their operators, quantifiers,
negation and bound scalar operands agree. IN keys likewise compare their query bodies.
Different or unproven keys do not share a slot; an ungrouped reference still reports `CS05017`.
Matching follows PostgreSQL's whole-expression comparison (`parse_agg.c:1451`).

`UPDATE` and `DELETE` act on one row at a time, so an aggregate in `UPDATE ... SET`
or in their `WHERE` fails while planning, as PostgreSQL rejects one in those clauses
(SQLSTATE 42803), with `Aggregate functions are not allowed in UPDATE SET.` or
`Aggregate functions are not allowed in WHERE.`. The statement fails
the same way over an empty table as over a populated one and changes no row. Until
the #1189 review it succeeded over an empty table and failed per row over a
populated one, with an uncoded `... is not supported by the executor yet.` message.
A wrong argument count is checked first, so `UPDATE t SET a = SUM()` reports
`CS01006`. Aggregates inside UPDATE/DELETE WHERE subqueries execute in the child's
scope, as do aggregates in scalar children of UPDATE SET.

| Aggregate | NULL and empty-input behavior | Result type |
|---|---|---|
| `COUNT(*)` | Counts every input row, including rows containing only NULLs. Empty input returns zero. | Nonnullable `Int64` |
| `COUNT(expr)` | Counts only non-NULL evaluated arguments. All-NULL or empty input returns zero. | Nonnullable `Int64` |
| `SUM(expr)` | Ignores NULL arguments. All-NULL or empty input returns NULL. | Nullable NUMERIC for exact inputs, REAL for REAL, DOUBLE for DOUBLE |
| `AVG(expr)` | Ignores NULL arguments in both the sum and divisor. All-NULL or empty input returns NULL. | Nullable NUMERIC for exact inputs, DOUBLE for REAL and DOUBLE |
| `MIN(expr)` / `MAX(expr)` | Ignore NULL arguments. All-NULL or empty input returns NULL. | Nullable argument type |
| `aggregate(DISTINCT expr)` / `aggregate(ALL expr)` | DISTINCT consumes each argument tuple once; ALL consumes every row. The aggregate's NULL rule applies. | Same as the aggregate |
| `ARRAY_AGG(expr [ORDER BY keys])` | Retains NULL elements. Empty input returns NULL. | Nullable one-dimensional array of the input type |
| `STRING_AGG(value, delimiter [ORDER BY keys])` | Skips NULL values; NULL delimiter is empty. Empty/all-NULL input returns NULL. | Nullable String |
| `LISTAGG(value [, delimiter]) WITHIN GROUP (ORDER BY keys)` | Same as STRING_AGG; omitted delimiter is empty. | Nullable String |

An ungrouped aggregate has one implicit group, so an empty input produces one
row containing the zero/NULL results above, subject to `HAVING` and pagination.
A nonempty grouping key produces no groups over empty input. For `GROUP BY ()` and
subtotals, see [grouping sets](#grouping-sets-and-subtotal-masks-1720-sq-h2).
NULL grouping keys compare equal for grouping. String grouping equality and
hashing use the same effective collation. Binary groups keep `Alice` and `alice`
distinct; case-insensitive groups combine them while preserving a member's
original spelling in the result.

Signed integers and NUMERIC use a checked `System.Decimal` sum. For these inputs
`AVG` divides by the non-NULL Int64 count using Decimal division, rounding to the
nearest representable Decimal with ties to even and up to 28 fractional digits.
For example, integers 2 and 5 have NUMERIC average 3.5.

`SUM(REAL)` uses single precision and `SUM(DOUBLE)` uses double precision.
Both floating averages accumulate and divide in double precision. Each addition
rounds in input order. NaN propagates, a single sign of infinity is preserved,
and adding opposite infinities produces NaN. An addition of finite values that
overflows to infinity raises `CS02002`. Result headers use the same types in
process and over the wire.

CASE, COALESCE, GREATEST and LEAST resolve and convert each alternative the same way
in grouping keys, aggregate arguments, grouped output, HAVING, ORDER BY and windows.
A repeated key reads its slot with its resolved source type in GROUP BY, ROLLUP, CUBE
and GROUPING SETS. SUM and AVG follow the input types above. Statistical aggregates
use their own transitions, and ARRAY_AGG keeps the resolved element type. An expression
over aggregate results applies the scalar rule to those types. For example, CASE WHEN COUNT(*) > 0 THEN -1 ELSE 0 END returns INTEGER, and
COALESCE(MAX(numeric_column), 0::REAL) returns REAL.

Aggregate expressions, output aliases (including inside scalar expressions),
and select-list ordinals can be used as `ORDER BY` keys in grouped/aggregate
queries under the ordering contract above. Aliases in `GROUP BY` or `HAVING`
remain outside this subset; use the source/grouping expression or repeat the
aggregate. GROUP BY ordinals report `CK00001`.

`DISTINCT` removes duplicate argument tuples after parameter coercion, under each
argument's collation and the exact numeric equality used by SELECT DISTINCT and GROUP BY.
Thus Int64 1 and Decimal 1.0 share a class, and NaNs share one class. Strict aggregates
skip NULL arguments before deduplication. Explicit `ALL` means the default. Distinct
state grows with the number of distinct values per group. Quantifiers cannot accompany
`*` (CS00003); COUNT with several arguments still fails with CS01006.

Ordinary aggregate calls accept an inner `ORDER BY`, which can affect the rounding
of floating SUM and AVG. The [SQL/JSON aggregate forms](#json-constructors-and-aggregates)
have their own grammar. Keys bind over the source row, may contain prepared subqueries, and use
ordinary expression rules: an integer is a constant, never a select-list ordinal.
Sorting is stable, with NULL first in ASC and last in DESC. With DISTINCT, each key must
structurally match an argument after column binding (CS05032 otherwise). Quantifiers
and inner ordering on a scalar call also fail with CS05032. The parser accepts these
modifiers without knowing which names the catalog makes aggregates.
Input and outer sorting observe statement cancellation during key evaluation and comparisons,
checking at most every 32 operations and preserving cancellation through runtime sort wrappers.

STRING_AGG(value, delimiter [ORDER BY keys]) uses PostgreSQL spelling; ISO LISTAGG(value
[, delimiter]) WITHIN GROUP (ORDER BY keys) executes through the same accumulator.
LISTAGG permits DISTINCT, requires WITHIN GROUP, and cannot also have an inner ORDER BY
(CS00003), including when its name is written as the quoted lower-case `"listagg"`, which
names the same function. Any other quoted spelling, such as `"LISTAGG"`, is an ordinary call:
it may parse, but the planner refuses it without WITHIN GROUP keys. An omitted LISTAGG
delimiter is empty. A delimiter may be a string literal, NULL literal, parameter or
enum expression. Each value after the first uses its own row's delimiter in aggregate
order. Other column or expression delimiters raise CK00001. Both arguments accept
String, Character and enum labels. Conversion to text trims CHAR padding.
JSON and other types fail with CS01006 and require CAST(... AS TEXT). NULL values are
skipped; a NULL delimiter contributes nothing. Empty/all-NULL input returns NULL; a
single value has no leading/trailing delimiter. The nullable String result takes its
collation from the value alone, independently of the delimiter and ordering keys.

STRING_AGG/LISTAGG use StringBuilder and fail with CS02002 as soon as the output would
exceed 1,048,576 UTF-16 units. Ordered calls check the minimum possible length
before sorting and the exact length as they append each value. Ordered DISTINCT
calls retain one representative per equivalence class, selected in sorted input
order. A case-insensitive text argument retains one spelling. An enum argument
retains each distinct label, including labels differing only by case.

Deferred frame modes and value modifiers, non-LISTAGG WITHIN GROUP, and LISTAGG ON OVERFLOW
(including ERROR and TRUNCATE) retain CK00001. ON OVERFLOW is matched contextually
inside LISTAGG and names the whole construct once; OVERFLOW remains an ordinary identifier.
FILTER adds one named clause; the T1 modifiers add none.

Reference behavior: PostgreSQL src/backend/parser/gram.y:16017-16129,
parse_agg.c:189-203,231-233 and parse_func.c:324-341; executor/nodeAgg.c:832-834,888-898;
utils/adt/varlena.c:4331-4366,4506-4515. Cohesion also provides ISO LISTAGG and
restricts non-enum delimiters to literals and parameters.

## Grouping sets and subtotal masks (#1720, SQ-H2)

`GROUP BY` accepts plain expression keys, `()`, `GROUPING SETS ((...), ...)`,
`ROLLUP (...)` and `CUBE (...)`, combined by Cartesian product. Composite `(a,b)`
items are units inside ROLLUP/CUBE. GROUPING SETS concatenates its children;
ROLLUP includes every prefix and the empty prefix; CUBE includes every subset.
ROLLUP and CUBE may appear inside GROUPING SETS. Nested composites and inner
GROUPING SETS flatten as in PostgreSQL; GROUPING SETS inside ROLLUP or CUBE is
refused during planning with CS00010 / 42601, including through a composite wrapper.
Repeated columns within a set collapse. Duplicate sets remain separate by default or
with `GROUP BY ALL`; `GROUP BY DISTINCT` removes them after expansion. The pre-DISTINCT
expansion limit is 4096 sets (CS05075 / 54001). GROUP BY ordinals remain unsupported.

Each set owns independent aggregate states, DISTINCT tuples and ordered-input
representatives. A logical aggregate evaluates FILTER once per input before its
arguments and ordering keys, then feeds the admitted values to every set. Volatile
logical calls are not shared. Absent grouping expressions read as NULL
in projection, HAVING, ORDER BY and correlated grouped-column reads. Real NULL keys
remain separate from subtotals. Empty input produces one row per empty set and no row
for nonempty sets; COUNT is zero and nullable native aggregates are NULL.

`GROUPING(expr, ...)` returns a non-NULL INTEGER mask. Its 1–31 arguments must match
grouping expressions of the associated query level and are not evaluated by the call.
The arguments determine that level: a call inside a subquery whose arguments refer
only to an outer level reads that level's mask, with or without an inner GROUP BY.
Arguments from different levels cannot match the associated level's grouping keys
(CS01062); the call's textual location does not create an inner mask.
The rightmost argument occupies the least significant bit; a bit is one when the
expression is absent from the current set. Repeated arguments repeat the corresponding
bit. `GROUPING_ID` is a documented Cohesion alias of GROUPING, not a separate PostgreSQL
primitive. Plain GROUP BY returns zero masks. `COHESION_SCHEMA.FUNCTIONS` lists
GROUPING and GROUPING_ID as SPECIAL FORM entries, with no catalog overloads or
independently invocable scalar callback. GROUPING is allowed in grouped SELECT,
HAVING and ORDER BY, outside ordinary aggregate inputs and grouping keys. In inline,
named and inherited window specifications, PARTITION BY and ORDER BY read zero on
plain GROUP BY and the current set's mask on ROLLUP, CUBE and GROUPING SETS.
Frame offsets reject GROUPING with CS05081 / 42P20. Reference mismatch is
CS01062 / 42803, argument count/star is CS01063 / 54023 and other invalid placement,
including a window aggregate's FILTER on either grouping path, is CS05074 / 42803.
CS05072/CS05032 reject FILTER/aggregate modifiers on GROUPING.

Grouping-set and grouping-mask plans charge retained state to StatementMemoryBudget and refuse with CS05067;
there is no spill. Plain GROUP BY uses its own state and the eligible hash spill path described above. EXPLAIN adds expanded
`grouping_sets` and `set_keys=[(...),...]` (zero-based grouping-key ordinals for
every expanded set, retaining duplicates), PostgreSQL mask order and
statement-budget/no-spill details for these queries. Views persist canonical grouping
syntax and reload it without a format change.

References re-derived against the local PostgreSQL clone: parser/parse_agg.c:348–358
(argument-level ownership), src/test/regress/sql/groupingsets.sql:676–684 (outer calls),
parser/parse_agg.c:1161–1169,
1746–1763,1864–2102 (limits, argument matching, expansion/deduplication),
parser/parse_clause.c:2223–2238 (composite items and nesting restriction), and
executor/execExprInterp.c:5310–5336 (mask bits). See also PostgreSQL's
[grouping-set semantics](https://www.postgresql.org/docs/current/queries-table-expressions.html#QUERIES-GROUPING-SETS).

## Set operations (#1114)

UNION, INTERSECT and EXCEPT accept optional ALL or DISTINCT. DISTINCT is the default.
UNION ALL concatenates inputs; UNION DISTINCT removes duplicates within and across inputs.
INTERSECT DISTINCT returns each common row once; EXCEPT DISTINCT returns each left-only row once.
For a row occurring m times on the left and n times on the right, INTERSECT ALL returns
min(m,n) copies and EXCEPT ALL returns max(m-n,0). NULL cells compare equal for set
membership, including multi-column rows. Equality and hashing use the same comparer as
GROUP BY and SELECT DISTINCT. Spelling of a collation-equivalent surviving row is unspecified.

INTERSECT binds tighter than UNION and EXCEPT; UNION and EXCEPT associate left to right.
Parenthesized operands may carry their own ORDER BY, LIMIT, OFFSET or FETCH. Without
parentheses those clauses belong to the combined result; placing them before another
operator is CS00003. TOP stays on its SELECT operand, so
`SELECT id FROM t UNION SELECT TOP 1 id FROM u OFFSET 1` skips a combined row.
Combined ORDER BY accepts first-operand output names (implicit names included) and positive
one-based ordinals only. Expressions, qualified names, absent output names and invalid ordinals
fail planning with CS02018; ambiguous names use CS01019. Combined OFFSET/FETCH shares
the ordinary Int64 count validation. Explicit NULLS FIRST/LAST follows the ordinary ordering contract.

Both inputs must have the same column count (CS05013 names both counts).
Types are checked before reading any row. The USING common-type rule selects a category-compatible
type with implicit registry casts, retaining the left candidate when conversions work in both
directions. Numeric one-way widening makes INTEGER with BIGINT produce Int64 values and metadata,
and DECIMAL with DOUBLE produce Double. Untyped NULL and string literals are unknown and take the other input's type; an all-unknown
pair becomes TEXT. Explicit CAST to TEXT remains typed and cannot match INTEGER. Type mismatches use CS02003, naming the one-based position and both types.
Length, precision and scale survive only when both input types and modifiers agree. A domain
survives only when every input has the identical domain and modifiers. Values convert before
duplicate comparison: TEXT combined with CHAR trims the latter through its registered text cast,
CHAR first with differing types or typmods becomes unconstrained CHAR and preserves full values,
including TEXT lengths; no declaration default CHAR(1) is applied. DATE combined with TIMESTAMP promotes calendar values. Output names come from the first input;
nullability is the OR of each operand's reported result metadata.

Set operations combine each column independently under the [collation rules](#collation-1025).
UNION, INTERSECT and EXCEPT require a determinate collation for duplicate or
membership comparisons, including INTERSECT ALL and EXCEPT ALL. UNION ALL can
carry an indeterminate column until a combined ORDER BY names that column or
its ordinal. A determinate result also governs IN subquery membership.
Derived and CTE outputs expose newly synthesized metadata, preserving the unified type and
collation without borrowing a physical source ordinal or expression.

Set bodies execute at the top level, in IN/NOT IN, EXISTS/NOT EXISTS, scalar subqueries,
derived tables, CTE definitions and INSERT query sources, including correlated operands.
`IN ((SELECT id FROM t))` is now membership, with redundant query parentheses removed
by canonical rendering. SELECT operands may omit FROM in both top-level and nested queries (#1373). Each subquery counts once toward the existing
32-level subquery limit; set nodes count individually toward the expression depth limit.
Parenthesized scalar queries followed by arithmetic, comparison or a list comma remain values
(PostgreSQL gram.y:15645,15899,15916). Parenthesized WITH retains the existing single subquery
refusal. Query lookahead is bounded; excess grouping parentheses retain their first-offending-token span.
All operands share one statement snapshot and catalog capture, see their transaction's own
writes, and retain existing INSERT atomicity and scalar-cardinality checks.

Compatible same-quantifier UNION chains flatten to one N-way materialization with O(total input)
time and memory before sorting; no accumulated prefix is copied per link. Other set nodes
materialize both operands and a hash membership/count table in O(L+R). Every remaining recursive
execution level checks the stack and reports CS05004. Sorting adds O(N log N). Execution
remains blocking; eligible set owners may spill as described above.
CORRESPONDING (including BY forms) remains T2 and reports one contextual CK00001.
Nested WITH remains excluded. LATERAL inputs and ORDER BY keys bound to derived outputs execute.

Reference anchors in the local PostgreSQL clone: `src/backend/parser/gram.y:845-846,13103-13115`
(precedence and select_with_parens), `parse_coerce.c:1362-1457,1648-1678` (types, unknowns
and modifiers), `analyze.c:1983-2006` (combined ordering), and
`src/backend/executor/nodeSetOp.c:128-160` (multiplicities).
UNION, INTERSECT and EXCEPT were already keywords; removing their unsupported rows and
keeping CORRESPONDING contextual changes no persisted identifier quoting, so the storage
format is unchanged. Persisted-text drift tests pin these four spellings.

### Boolean search conditions (#1190)

WHERE, JOIN ON, HAVING, ON CONFLICT DO UPDATE WHERE, searched CASE WHEN, truth tests
(IS TRUE/FALSE/UNKNOWN) and operands of AND, OR and NOT require BOOLEAN. A known non-Boolean type, including arithmetic,
CASE or aggregate results and supplied parameters, fails planning before rows are read
with CS02003 / SQLSTATE 42804, naming the construct. Runtime checks enforce the same
rule for values whose types were unknown. An untyped NULL is UNKNOWN and retains SQL
three-valued logic; CAST(NULL AS INT) is a non-Boolean typed expression and is refused.
Only TRUE admits a row or selects a searched CASE arm. Boolean AND/OR keep their
short-circuit order; simple CASE compares values and does not require Boolean WHEN values.

CASE and COALESCE resolve their result before Boolean admission. An all-unknown set
of string/NULL alternatives resolves to TEXT and is refused in a Boolean position (CS02003),
even when every string spells a Boolean. With a declared Boolean alternative, unknown
Boolean strings convert during binding; invalid strings refuse with CS02022.
Boolean input string literals accept `t`, `true`, `f`, `false`, `yes`, `no`, `on`, `off`, `1`, `0`, `y`
and `n`, case-insensitively (PostgreSQL src/backend/utils/adt/bool.c:37-109). Other strings
in a direct Boolean position fail with CS02003; text columns and text parameters do not
acquire this literal coercion. Invalid unknown alternatives use CS02022 as described above.
Table CHECK and domain CHECK use CS02003 / 42804 for non-Boolean positions; an
incompatible CASE/COALESCE result first reports CS02080 / 42804.

Opening a database binds stored SQL function bodies without reapplying declaration-only
Boolean-position validation. An invalid legacy operand or an application function whose
result is no longer Boolean fails when the stored body is invoked with CS02003;
it does not prevent the database from opening.

## Quantified comparisons (#1718)

Scalar `expr op ANY|SOME|ALL (query)` executes for `=`, `<>` (or `!=`), `<`, `<=`, `>` and `>=`.
SOME is synonymous with ANY; canonical text retains its spelling. The query must
return exactly one column, including when empty (CS05013). Correlated references
use the same lexical scopes as IN and EXISTS. Query bodies may contain set
operations, derived sources and references to an enclosing WITH.

ANY/SOME combines comparisons with OR; ALL combines them with AND. Empty ANY/SOME
is FALSE and empty ALL is TRUE, even with a NULL left operand. A nonempty result
with a NULL left operand is UNKNOWN. A NULL comparison contributes UNKNOWN unless
a TRUE decides ANY/SOME or a FALSE decides ALL. Projection retains UNKNOWN as NULL;
WHERE admits only TRUE. These rules follow PostgreSQL
src/backend/executor/nodeSubplan.c:244-269,399-427.

Comparisons use the ordinary scalar numeric, temporal, binary, CHAR and collation
rules, including CS02055 / 42804 for incompatible non-NULL values when compared.
Explicit left COLLATE overrides the child output collation; otherwise the child
column contributes declared collation strength, as for IN. The Boolean result
contributes no text collation. Scalar folding evaluates the left operand once for
a nonempty set and skips it for an empty set, including correlated scalar children.
Independent subqueries retain eager statement preparation. Folding stops on a deciding truth
value. Set children use the existing materialization strategy: independent children
run once per statement, correlated children per outer frame. Child projection
evaluation is not guaranteed to stop at a deciding comparison. Lazy CASE, COALESCE
and Boolean branches skip unvisited correlated children.

The existing 32-level subquery and whole-expression depth limits apply. Quantified
subqueries in UPDATE SET, INSERT VALUES, RETURNING and LIMIT/OFFSET remain excluded.
CHECK and DEFAULT refuse every subquery form. Row-value syntax retains CS00003.
ANY and SOME remain contextual identifier spellings and keep their canonical quoting.
[Quantified array comparisons](#one-dimensional-arrays) use the expression operand grammar.

## Subqueries and query-source inserts (#1021)

Subqueries are separate planned queries. An uncorrelated assignment or projection child materializes once
per occurrence under the statement snapshot; a child referencing an enclosing scope executes for
each outer row. When its condition compares a column with a value of the outer row, the child finds
its rows by an index, or the statement keeps the rows by that column if its memory budget allows
it. Neither changes the rows, their order or an error. Supported forms are correlated and
uncorrelated `IN (SELECT ...)`, `NOT IN (SELECT ...)`, `EXISTS (SELECT ...)`,
`NOT EXISTS (SELECT ...)`, and scalar `(SELECT ...)` expressions. They compose
with the supported SELECT projection, WHERE, INNER JOIN/ON, GROUP BY/HAVING,
ORDER BY, LIMIT, and OFFSET surface, including nested queries and wire execution.
A SELECT without FROM reads one implicit row (#1373), so SELECT 1 and SELECT f(1)
return one row. WHERE FALSE or NULL and LIMIT 0/OFFSET 1 can remove it; aggregates,
ordering, DISTINCT, set operands, derived tables and views use ordinary query semantics.
A wildcard without FROM fails with CS05013. Scalar and IN queries must return
exactly one column; EXISTS accepts any valid select list. Its columns and functions must exist, but
its expressions do not run, and the query ends at its first row. So EXISTS (SELECT 1/0 FROM t) is
TRUE for a table with rows, as in PostgreSQL. With OFFSET, grouping, windows or a set operation, the
expressions run.

| Form | Result semantics |
|---|---|
| `IN` | TRUE for an equal non-NULL member. Without a match, a NULL member or a NULL operand against a nonempty result yields UNKNOWN. Empty results produce FALSE, even for a NULL operand. |
| `NOT IN` | FALSE for an equal non-NULL member. A NULL-containing result produces UNKNOWN for otherwise nonmatching operands, so WHERE retains no rows. An empty result produces TRUE, including for a NULL operand. |
| `EXISTS` / `NOT EXISTS` | Test whether the result has any rows; projected NULLs count as rows. Empty results produce FALSE / TRUE. |
| Scalar subquery | One row supplies its value, no rows supply NULL, and more than one row raises a cardinality error. An arbitrary first row is never selected. |

Every child query uses the containing statement's MVCC snapshot and transaction
context; it never creates another read view. Inner and outer stored rows
therefore observe the same instant. Children and INSERT sources can join system
relations with each other or with stored tables. Their relation bindings request the
containing statement's one catalog image, including system relations in JOIN targets.
Materialization retains the output type
and collation, including NULL and empty scalar results.

`INSERT ... SELECT` maps the result columns to the specified destination list,
or to all destination columns when the list is omitted. Planning validates the
column count and declared type compatibility even when the source returns no
rows. Destination coercion and the literal-insert path enforce defaults for
omitted columns, nullability, CHECK, primary/unique keys, and foreign keys for
every selected row. Any failure leaves none of the statement's rows inserted.
A source that can read the destination finishes under the statement snapshot before the
first write. Newly inserted rows cannot feed back into the query. An independent scan can
continue across batches. A constraint in an early batch can fail before a later source error.
A failed statement can consume identity and sequence values.

Each batch takes up to 1,024 rows and aims for 1/64 of the statement memory budget. It can
always take its first row. Key locks are ordered per batch and stay until the transaction ends.
Overlapping inserts and upserts can deadlock. The victim begins again where a write conflict would
begin again. When it reports `CS04065`, roll back its transaction and retry.
ON CONFLICT works in batches too, and a row may refer to one of its own table that a later batch
brings. Such a key, and the place of each row that DO UPDATE wrote, count against the grant until
the statement ends. Two kinds of statement need one batch for all rows:

- DO UPDATE, if it assigns a column of a unique index, if the table has a partial unique index or
  a unique generated column, or if the clause or RETURNING calls a function that may read the table.
- A sequence call in RETURNING, if the statement has DO UPDATE, if a column default draws from a
  sequence, or if RETURNING calls a function that may read the table.

Such a batch must fit the grant. All RETURNING rows share one result and count against the grant
until delivery. Either limit can refuse the statement with CS05067.

Names resolve in the innermost FROM/JOIN scope first, then through enclosing
query scopes, including references two or more levels out. Local names and aliases
shadow outer ones; a matching local qualifier with a missing column does not fall
back outward. Ambiguity within any one scope reports located `CS01015`.
Correlated children execute in SELECT lists, WHERE, HAVING, JOIN ON, ordering,
grouping expressions, UPDATE/DELETE WHERE and scalar UPDATE assignments. Each outer row independently follows
the NULL, empty-set and scalar cardinality rules above, including repeated and NULL
correlation values. CASE, COALESCE and Boolean short-circuiting retain lazy evaluation.
Value slots belong to each evaluation frame; nested executions cannot overwrite
another outer row's results. Retained BYTEA results detach on every delivery.

In a grouped outer query, a child evaluated over completed groups may reference
grouping-key columns only. A reference to any other outer column reports
`CS05017`, naming the column. Subqueries within aggregate arguments, WHERE and
ON evaluate over source rows. Aggregate levels follow the lowest variable or
aggregate dependency, descending into nested query bodies and adjusting levels.
An aggregate belonging to an outer level reports `CK00001` before grouped-column
validation, with explicit, implicit or absent outer grouping. Relocating it to an
enclosing query is outside this subset. A mixed aggregate with a local dependency
executes at its own level. A scalar count query can read its own relations. A reference
to a column of the paginated query or an ancestor reports `CS01005`.
PostgreSQL's reference implementation searches parent namespaces in
`src/backend/parser/parse_relation.c:151-179`, and rejects ungrouped outer columns in
`parse_agg.c:1545-1564`; its aggregate level analysis is at `parse_agg.c:646-690,762,850`.
Grouped outer references compare bound grouping values and types, including USING
merges and coercions (`parse_clause.c:1722`); aggregate arguments at the grouped level
may read its ungrouped source columns (`parse_agg.c:1385-1405`).
Query nesting permits at
most **32 subquery levels**, including derived bodies. The first subquery in an assignment,
VALUES row or count consumes one level. Level 33 reports `CK00001` before recursive parsing continues.
Each subquery is also one level of the statement's expression tree, and its
clauses nest below it, so the [expression nesting limit](#expression-nesting-limit-1151)
(256 levels by default) bounds the statement as a whole, subqueries included. The
32-level subquery limit is fixed; it does not follow the configured expression limit.

An UPDATE SET scalar child may reference the current target row and any UPDATE FROM sources.
An independent child runs once at its first use, including a child that calls a volatile function.
A correlated child runs for each selected row. Both read the statement snapshot, including earlier
statements in the same transaction. An index on the assigned column does not change the rows
visited or the values seen by a child. MERGE action conditions and values retain their own lazy
subquery evaluation. ON CONFLICT DO UPDATE SET and WHERE and every RETURNING list retain CK00001.
Row-valued assignments report CS00003 at the target list. For `SET (a,b) = (SELECT ...)`,
the parser also reports CK00001 at the SELECT.

Each scalar child written in INSERT VALUES occupies a separate expression slot. Multi-row VALUES
evaluates each occurrence against the same pre-insert snapshot, including reads of its destination.
Assignments follow ordinary type coercion, constraint timing and written-row RETURNING rules.

Subqueries in CHECK and DEFAULT declarations are permanently excluded. CHECK describes one row.
A later change to a table read by a subquery would never revalidate that CHECK. A column or table
CHECK in CREATE TABLE, ADD CONSTRAINT, a column definition in ALTER TABLE, and a domain CHECK
report `CS01075` (`cannot use subquery in check constraint`). Column and domain DEFAULTs,
including ADD COLUMN and ALTER COLUMN SET DEFAULT, report `CS01076`
(`cannot use subquery in DEFAULT expression`). A column DEFAULT that calls a table-reading
function, even through a wrapper, also reports `CS01076`. A CHECK admits only IMMUTABLE
functions and refuses such calls with `CS03059`. The direct subquery diagnostics match the expression kinds
in PostgreSQL 16.15. [PostgreSQL parser source](https://github.com/postgres/postgres/blob/7d3e000c5961a544302072058a1184e9a588837b/src/backend/parser/parse_expr.c#L1710-L1772)

CREATE INDEX WHERE requires an immutable row predicate and refuses subqueries with CS05091.
ON CONFLICT index inference predicates retain CS05092. Index keys accept column names only.
Both generation kinds allow immutable expressions under the generated column rules. CREATE DOMAIN accepts a literal DEFAULT and a
CHECK over VALUE. ALTER DOMAIN has no executable grammar. The code-first Default and
DefaultSql entry points accept literal values only. A code-first CHECK uses a SQL predicate.
Its existing persisted sequence dependency check (CS03074) precedes expression validation.
Nested WITH remains excluded with CK00001.
Quantified comparisons add one measured named clause beside SUBQUERY.

## Common table expressions (#1116)

`WITH a [(column, ...)] AS (SELECT ...), b AS (SELECT ... FROM a) ...`
executes before SELECT, INSERT, UPDATE, DELETE or MERGE. The ISO query-source spelling
`INSERT INTO target WITH a AS (SELECT ...) SELECT ... FROM a` also executes.
The public AST exposes each statement's `CommonTables` and each definition's name,
output column list, body and source location. This adds exactly one advertised clause.
Contextual names such as `top` and `ties` work in WITH definitions and relation
references, including `WITH recent AS (...), top AS (SELECT ... FROM recent) SELECT ... FROM top`.

Each body sees earlier definitions. Unqualified reads resolve a CTE before a stored
table; a schema-qualified name bypasses that scope. A non-recursive self-reference
resolves the stored table, as does a name matching a later sibling when a stored
table exists. A CTE has no schema-qualified column identity: `t.id` or an alias
can name its output, while `dbo.t.id` requires a stored FROM entry or an enclosing
stored relation through correlation (otherwise CS01015, missing FROM-clause
entry). A CTE and a stored relation with the same unaliased name conflict
(CS01019); alias one to distinguish them. DML targets always resolve through the catalog, so
`WITH t AS (SELECT 1 AS id) DELETE FROM t` deletes from stored t. A target naming
only a CTE fails as an unknown table. Scalar and aggregate SELECT bodies may omit
FROM and operate on one implicit row; a wildcard still requires a relation.
This implicit row applies to every FROM-less SELECT, including set-operation operands,
subqueries and derived tables nested in that body (#1373). Constant bodies run the same planning checks, including
CS05017 for aggregates in WHERE even when the definition is unused.
FROM-less top-level and nested queries use the same implicit row (#1373).

Every definition is bound before execution, including unused definitions. Duplicate
names and unresolved references to later siblings use `CS01026` before any row
is read; a same-named stored table is resolved before the forward-reference hint.
An empty output column list is `CS00003`; a supplied list must have exactly the
body's output width (`CS05013`). Names use the catalog's case-insensitive rules.
Column renaming preserves types, bounds, nullability, domains and collations.

Every reachable definition materializes once per statement through the derived
relation contract, including references in joins, scalar, IN and EXISTS subqueries.
Unused definitions and their otherwise-unused dependencies never execute; binding
validates their count expressions and predicates without evaluating counts or seek bounds.
All CTEs share the statement's MVCC and catalog snapshots; catalog bindings inside
bodies request the same catalog image under auto-commit. Retained binary cells and
delivered copies follow the ordinary relation ownership rules.
Before DML writes, all reachable definitions materialize in declaration order.
Source rows cannot see rows the statement later inserts or deletes. A failure
rolls back the whole statement and preserves an explicit transaction. Identity
columns allocate one value for each inserted row through the existing insert path.
EXPLAIN includes WITH, materialization and constant-source operators without running them.

WITH inside subqueries, derived tables or CTE bodies, modifying CTE bodies,
`AS [NOT] MATERIALIZED` and SEARCH/CYCLE report `CK00001`.
A WITH list followed by another command kind reports `CS00003`.
Capability scanning continues through advertised WITH lists, OVER and WINDOW;
Direct NATURAL mutation-source joins and deferred window forms retain their capability diagnostics.

## WITH RECURSIVE binding and fixpoints (#1719, SQ-R1/SQ-R2)

WITH RECURSIVE declares visibility of every name throughout its WITH list. Acyclic
entries bind in dependency order and keep ordinary reachable-only materialization.
Unqualified self-references identify recursive entries; schema-qualified names still
resolve in the catalog. Mutual recursion reports CK00001. A recursive entry requires
an anchor UNION [ALL] recursive term and exactly one self-reference in the latter.
The anchor fixes output names, width, types, modifiers, domains and collations before
the recursive FROM binds. A complete column list renames the output. Unknown anchor
NULL/string output becomes text. Overall UNION type/modifier and collation changes
report CS02066 and CS02067 with cast/COLLATE hints; widths report CS02065.

The recursive reference cannot appear in the anchor, in scalar/IN/EXISTS/quantified
subqueries, on a nullable outer-join side, under INTERSECT ALL, or on either side of
EXCEPT ALL or the right of EXCEPT DISTINCT. INTERSECT DISTINCT, the left of EXCEPT
DISTINCT, preserved outer-join sides and derived FROM queries follow PostgreSQL's
allowed forms. Aggregates at the level containing the reference are invalid;
independent subquery aggregates remain allowed. Outer-only subquery aggregates
owned by the recursive level also report CS01061, including projection, HAVING and
ORDER BY subqueries over grouped recursive inputs (PostgreSQL
`src/backend/parser/parse_agg.c:646-690,1327-1334`). Top-level recursive UNION ORDER BY,
LIMIT/FETCH and OFFSET use CK00001. A locking clause in the CTE body reports
CS01079. SEARCH/CYCLE, CREATE RECURSIVE
VIEW, nested WITH and modifying CTE bodies remain CK00001.

SQ-R2 executes the anchor once, then evaluates the recursive term over only the
previous iteration's accepted rows until an iteration is empty. UNION ALL retains
every row; UNION compares against every accepted row, with NULLs equal and the
anchor's SQL collation and CHAR equality. Conversion to anchor types precedes
membership checks. There is no implicit recursion-depth limit.

CTE scans pull on demand. Each reader owns a position in one shared buffer; the
furthest reader advances its producer. Working and intermediate tables are disjoint
immutable ranges of that buffer. This avoids duplicate payload storage while
preserving PostgreSQL's iteration boundaries. An outer LIMIT, EXISTS or scalar
subquery can stop production early, including when a CTE has multiple readers.
ORDER BY, grouping and INTERSECT/EXCEPT still need their complete inputs.
Within recursive statements, windows, sorts and set operations consume completed inputs; an unbounded
blocking input exhausts StatementMemoryBudget with CS05067. Grouping of native
COUNT, SUM and AVG consumes rows as they arrive and retains keys and aggregate
state; other aggregates keep their accounted, completed inputs. Infinite pipelines
with bounded retained state, such as COUNT or a top-K sort, require cancellation;
there is no growing state for the memory budget to refuse. Correlated IN,
ANY/SOME and ALL compare each row as it arrives and stop at the first decisive
comparison; UNKNOWN remains undecided until completion (PostgreSQL
`src/backend/executor/nodeSubplan.c:399-427`). Independent sets may materialize.
Correlated slot ownership expires when its frame advances; independent cached
results retain their statement lifetime.
Single-pass scans reclaim consumed prefixes after all readers have passed them and
the old working range has expired. Rescannable consumers retain history; UNION
DISTINCT retains its membership set throughout production.

The working/intermediate ranges, shared buffer, DISTINCT hash state and retained
query scratch share StatementMemoryBudget (default 64 MiB). Reservations include
container growth and reference-identity payload accounting. Eligible working rows, retained results
and UNION duplicate state spill at their original admission boundary. Other recursive scratch
retains its original CS05067 memory refusal. Cancellation is checked on every produced or
scanned row and at each iteration. All grants unwind on completion, early stop,
refusal or cancellation. EXPLAIN shows RecursiveUnion and WorkTableScan;
EXPLAIN ANALYZE adds iteration, accepted-row and candidate counters.

A table or query that reads no recursive entry keeps the plan it has without the WITH; an input of a
statement that reads one keeps its restrictions and index seeks. Ordinary CREATE VIEW definitions
containing WITH RECURSIVE freeze the anchor metadata, execute on demand and rebind after reopen.
CREATE RECURSIVE VIEW remains excluded. No catalog, storage or wire format changes are needed.

IsRecursiveScope records the list modifier on each AST definition, independently
of whether it self-references. Binding retains the existing case-insensitive name
rules, requires complete output-name lists and conservatively makes recursive
columns nullable. Independent ready definitions retain declaration-order priority.
The [locking clause](#select-locking-clauses) is contextual. Qualified
identifiers such as `t.for` with implicit aliases `share`,
`no` or `key`, and explicit `AS share`, retain their ordinary meaning. Incomplete
strengths such as FOR NO or FOR KEY UPDATE remain CS00003. The strength names
follow PostgreSQL `src/backend/parser/gram.y:13803-13840`.

WITH RECURSIVE before MERGE is refused with CK00001 at RECURSIVE, even for acyclic
definitions (PostgreSQL `src/backend/parser/parse_merge.c:124-129`). Plain WITH
before MERGE remains supported and shares SELECT's CTE binding and materialization.
These contextual exclusions do not change the 102/102 declared-clause count.

References re-derived from the local PostgreSQL clone: src/backend/parser/parse_cte.c:
345-400 (output checks and hints), 580-632 (unknown anchor output), 648-725 and 863-906
(dependencies), 915-1019 (form/tails), 1027-1199 (references and joins), 1209-1277
(set operands); parse_collate.c:807-860 (implicit default and conflicts);
parse_agg.c:1327-1334 (aggregates); nodeRecursiveunion.c:68-167 (working-table fixpoint) and nodeCtescan.c:74-129 (shared read pointers and demand). No reference code is copied.

| Code | Condition | PostgreSQL SQLSTATE |
| --- | --- | --- |
| CS01054 | Recursive definition lacks a top-level anchor UNION [ALL] recursive term | 42P19 |
| CS01055 | Recursive reference in the anchor | 42P19 |
| CS01056 | Recursive reference inside a scalar, IN, quantified or EXISTS subquery | 42P19 |
| CS01057 | Recursive reference on the nullable side of an outer join | 42P19 |
| CS01058 | Recursive reference under INTERSECT ALL | 42P19 |
| CS01059 | Recursive reference in a prohibited EXCEPT operand | 42P19 |
| CS01060 | Recursive term has more than one self-reference | 42P19 |
| CS01061 | Aggregate at the query level containing a recursive reference | 42P19 |
| CS02065 | Recursive anchor, recursive output or declared column-list width mismatch | 42601 |
| CS02066 | Recursive UNION changes the anchor type, domain or type modifiers; cast hint | 42804 |
| CS02067 | Recursive UNION changes or conflicts with the anchor collation; COLLATE hint | 42P21 |
| CS05067 | Recursive memory admission fails and eligible temp storage cannot complete it | 53200 |

## Derived tables and DML predicates (#1113, part b)

`FROM (SELECT ...) AS d`, `(SELECT ...) d (a, b)`, JOIN targets and comma items
are query relations. An alias is required; an optional column list must name
every output exactly once by position (its length must equal the output width).
Both shorter and longer lists fail during planning with `CS05013`; unlike
PostgreSQL, a partial list does not fill remaining names from the target list.
Empty or whitespace-only output names also fail with `CS05013`, preserving
the session and any open transaction.
The alias hides all underlying names; an unknown or hidden qualifier reports
located `CS01015`. Duplicate output names remain ambiguous when referenced.
Output storage types, length/precision/scale, nullability, shared domains and collation provenance survive
materialization, including empty results. WHERE, GROUP BY/HAVING, ORDER BY and
LIMIT/OFFSET inside the body apply before the enclosing query reads its rows.
Stored, system and derived sources can join each other, including LEFT null
extension. An uncorrelated body executes once under the enclosing statement context;
a correlated body re-evaluates for each enclosing frame.

Correlated and uncorrelated scalar, membership and existence subqueries also execute in
UPDATE/DELETE WHERE. Their children materialize before any target mutation, so a
self-reading DELETE compares against the pre-statement values. A child sees
the session's uncommitted changes; rollback restores target rows and cascades.
System relations in these predicates and in derived bodies request the same one
statement catalog snapshot as ordinary SELECT children.

An unmarked derived body that needs a sibling FROM item receives `CS01073` at that reference. A LATERAL hint appears when adding the keyword would make the sibling visible. LATERAL bodies use the preceding namespace described under Joins.
Typos and nonexistent or hidden qualifiers retain located `CS01015`.
An enclosing-query reference from a derived table nested in a subquery resolves
through the ordinary outer scope chain and executes for that outer row. Independent
derived bodies retain one materialization per statement. Set operations inside derived
bodies execute. Outer ORDER BY keys bound to derived outputs, including aliases and
ordinals, execute with the same NULL placement rules as stored inputs (#1112). Ordering
within derived bodies containing further derived inputs also executes. These extensions
add no named clause, catalog format or wire payload. PostgreSQL's local reference
uses `RangeSubselect` in `src/backend/parser/gram.y:13938-13956` and isolates its
namespace in `parse_clause.c:407-457`. The required alias and full-width column
list are this dialect's explicit subset rules.
Projected metadata follows `parse_relation.c:1715-1721`; qualified USING columns
keep physical metadata while the unqualified output keeps merged metadata.
Projected IN/NOT IN outputs are BOOLEAN regardless of the membership element type.
Default-only collation on a computed output remains inherited rather than becoming
a declared override. A declared source column or explicit inner COLLATE supplies
declared strength (priority 2), including explicit binary. Conflicting declarations
yield no declared collation on the derived column. Missing-reference classification
follows `parse_relation.c:3759-3789`.

## Parse memory limit

One statement has **64 MiB** of estimated parse memory by default.
`QueryParserOptions.ParseMemoryLimit` takes a positive byte count. It covers
the retained text, syntax tree and working collections across all clauses.
`CS05114` names the limit and marks the token that would exceed it. The session
remains usable.

The engine takes this limit from `SqlDatabaseEngineOptions.StatementMemoryBudget`,
and never sets it below 1 MiB.
Parsing and execution each have a separate allowance of that size. Execution can
still exhaust its own grant (`CS05067`). A caller parsing a typed request controls
its parse limit. The engine does not repeat that work on an existing tree.

These compact ASCII statements fit and run at the default limit. One more row
or value in the same format exceeds it. The counts depend on the text and its
shape, including the length of each literal.

| Statement with comma-separated items and no terminator | Rows or values | Statement bytes |
|---|---:|---:|
| `INSERT INTO t VALUES(1,2),(1,2)…` | 222,640 | 1,335,859 |
| `INSERT INTO t VALUES('…'),('…')…` with 100 x characters per value | 114,289 | 12,000,364 |
| `SELECT c FROM t WHERE c IN (1,1,…)` | 543,695 | 1,087,418 |

Send a larger load in several statements or raise the statement memory budget.

## Expression nesting limit (#1151)

ISO SQL leaves nesting limits implementation-defined. The dialect takes a middle
course between SQL Server, which fixes small limits on particular constructs, and
PostgreSQL, which bounds only the stack (owner decision of 2026-10-01): it counts
**genuine nesting only**, against **one documented, configurable limit**, and keeps
a **stack check as the backstop** for whatever the limit admits.

- **The limit.** An expression nests at most **256 levels** by default. An engine
  sets its own within **32..4096** (`SqlDatabaseEngineOptions.ExpressionNestingLimit`,
  or `ExpressionNestingLimit` on the engine builder) and refuses a value outside that
  range with `ArgumentOutOfRangeException` when it is created. A parser takes the
  limit from `SqlQueryParserOptions.ExpressionNestingLimit` and checks the range when
  it is constructed; any other parser options, or none, give the default.
- **Tree depth counts.** Every node of the expression tree is a level: an
  arithmetic, concatenation or comparison operator, a predicate (`IS NULL`,
  `BETWEEN`, `IN`, `LIKE`), `NOT`, a sign, `CASE`, `CAST`, `COLLATE`, a function call
  (its arguments sit one level below it), an `IN` list (its values sit one level
  below it), a subquery, and the leaf at the bottom (a literal, column, parameter or
  `*`, the `*` of `COUNT(*)` included). Depth is measured on the tree, so an
  arithmetic chain counts every link: `1 + 1 + ... + 1` with N terms is N levels
  deep, and so are N - 1 signs over a column or N - 1 nested `ABS(...)` calls. A
  subquery's clauses count below the subquery, so the limit spans the whole
  statement: `SELECT (SELECT <255-level expression> FROM u) FROM t` is at the
  default limit.
- **Parenthesis nesting counts.** Grouping parentheses are not nodes, so they add no
  level to the tree, but at most as many pairs as the limit may enclose any point of
  an expression. A subquery's, call's, `IN` list's or `CAST`'s own parentheses are
  part of that construct, not grouping.
- **A flat `AND` or `OR` chain does not.** A run of terms joined by `AND` (or by
  `OR`) at one level is one node however many terms it has, as in PostgreSQL:
  `a = 1 OR a = 2 OR ... OR a = 10000` is three levels deep (the `OR`, the
  comparisons, their operands), and it parses, plans and executes, in process and
  over the wire. A parenthesized chain that opens a chain of the same operator is
  part of it (`(a AND b) AND c` is the chain `a AND b AND c`); one in a later
  position is a nested chain and a level (`a AND (b AND c)`). Evaluation is
  unchanged: the terms run first to last, the first that decides the result ends
  the chain, and three-valued logic gives the result the nested binary operators
  gave (see Short-circuit under [Arithmetic and numeric faults](#arithmetic-and-numeric-faults-1069)).

Deeper text reports `CS00006` at the token where the limit was crossed: the link of
a chain that made it too deep, the operand that would be one level too deep, the
operator of an `AND`/`OR` chain that would be one level too deep, or the first `(`
past the limit. The message names the limit (`Expression nesting exceeds the
supported limit of 256 levels.`). The rest of the statement is not parsed, so the
parser reports nothing further, and the statement keeps only its command type, so it
never executes: the text-execute seam throws `DatabaseParseException`
(`ParseFailure` on the wire, with the connection still usable), and a typed request
returns an error result carrying the diagnostic. Diagnostics the parser reported
before that point are kept, including lexical and unsupported-clause diagnostics
from the prefix the parser read.
Before #1151 nothing bounded nesting: a 200,000-term expression overflowed the
stack, which .NET cannot catch, so one statement ended the process, and over the
wire every session of the server with it.

**Calls to SQL functions** include the depth of the resolved body along the path to
each call. A sibling expression does not add to this depth. For example, with a limit
of 32, a chain of 32 nested calls ending in a one-level body exceeds the limit.
The scalar query in a function body also counts toward the 32-level subquery limit.

**The engine's limit holds on every seam.** The engine parses statement text with
its own limit, which covers every statement a wire client sends. A typed request was
parsed by its caller, perhaps with a higher limit, so the parser records how deep
each statement nests (`SqlQueryStatement.ExpressionNestingDepth`, the greater of its
deepest tree and its deepest parentheses), and the engine refuses a request that
nests deeper than its limit with an error result carrying `CS00006`
(`Expression nesting of 300 levels exceeds this engine's limit of 256 levels.`),
exactly what parsing the text itself would have decided. A request over a query the
parser did not return as a statement, such as a subquery taken out of a parsed
statement, has no parser's measure and is held to the depth of its own expression
tree, which is what the engine's walks recurse through. `SqlQueryRequest.FromSql`
parses at the default limit; a caller targeting an engine configured with another
limit passes it through the overload that takes `SqlQueryParserOptions`, so the
typed path applies the same nesting rule as the text path.

| Written | Levels | Result under the default limit |
|---|---|---|
| `1 + 1 + ... + 1`, 256 terms | 256 | Parses and executes |
| `1 + 1 + ... + 1`, 257 terms | 257 | `CS00006` at the 256th `+` |
| `- - ... - a`, 255 signs | 256 | Parses and executes |
| `ABS(ABS(... 1 ...))`, 256 calls | 257 | `CS00006` at the innermost `1` |
| `((( ... 1 ... )))`, 256 pairs | 1 | Parses and executes |
| `((( ... 1 ... )))`, 257 pairs | 1 | `CS00006` at the 257th `(` |
| `a = 1 AND a = 2 AND ...`, 10,000 comparisons | 3 | Parses and executes |
| `a = 1 OR (a = 2 OR (... OR (a = 256)))`, 256 comparisons | 257 | `CS00006` at the 255th `OR` |
| `a IN (1, 2, ..., 10000)` | 2 | Parses and executes |

**Compared with SQL Server and PostgreSQL.**

| | SQL Server | PostgreSQL | This dialect |
|---|---|---|---|
| Long `AND`/`OR` chains | Thousands of terms; an expression holds at most 65,535 identifiers and constants (error 8632) | One n-ary `BoolExpr` per chain, bounded by the stack alone | One n-ary `SqlLogicalExpression` per chain, one level of the limit |
| Fixed construct limits | `CASE` nests at most 10 levels (error 125); subqueries at most 32 | None | Subqueries at most 32 (`CK00001`); every other construct only by the expression limit |
| Expression nesting | No documented limit; a statement too deep for the server's stack fails (error 8631) | None beyond `max_stack_depth` (2 MB by default) | A documented limit, 256 by default, configurable within 32..4096 (`CS00006`) |
| Stack backstop | Error 8631 | `check_stack_depth()`: SQLSTATE 54001, stack depth limit exceeded | Stack checks in the parser and every walker: `CS05004`, SQLSTATE 54001 |

From SQL Server the dialect takes a fixed, documented limit that a client can rely
on and an operator can tune; from PostgreSQL it takes n-ary chains, which make long
generated predicates cheap, and the stack check as the last line of defense rather
than the only one.

**Stack.** The limit bounds how deep a statement nests, not how much stack the
thread that runs it has. Each level of parentheses, call arguments, `CASE` or `CAST`
costs the parser about 1 to 2 KB of stack in a release build, depending on how far
the JIT has optimized it, and about 6 KB in a debug build. In a release build the
deepest text the default limit accepts, 256 pairs of parentheses around 255 nested
calls, parses on a 1 MB thread, and a default .NET thread has more (1.5 MB on
Windows); a debug build needs about 3 MB for it. A higher configured limit admits
text no default thread can parse: 4,000 nested parentheses need several MB. Wherever
the stack runs out first, the statement fails instead of the process. The parser
checks the stack each time it recurses and reports `CS00007` (the text is within
the dialect and parses on a thread with more stack). An engine reports a statement
whose parse, or any later walk, runs out of stack as `CS05004` (ISO SQLSTATE
54001, statement too complex): a `DatabaseException` in process, `ExecutionFailure`
on the wire, with the session and any open transaction intact as for any failed
statement. A statement within the limit therefore executes or fails with
`CS05004`; it never ends the process.

**Persisted definitions stay openable.** `CREATE TABLE` and `ALTER TABLE` parse
with the engine's limit, so a stored `CHECK` or `DEFAULT` is never deeper than the
limit of the engine that stored it. Its canonical text (see [Persisted definitions
are canonical](#persisted-definitions-are-canonical)) has the same tree, and the
renderer adds at most one pair of parentheses around a node, so the stored text also
nests its parentheses no deeper than that tree. The engine reads persisted
definitions back at the highest limit, 4096, because the limit decides which
statements an engine accepts, not which databases it opens: a definition stored
under one engine's limit opens, and is enforced, under every other, including one
that would refuse the same text as a statement. `SqlExpressionRenderer` refuses a
tree deeper than 4096 levels with `NotSupportedException`, because no parser would
read its text back. An `AND`/`OR` chain renders term by term to the text the nested
binary form rendered (`a AND b AND c`, `a AND (b AND c)`), so canonical text stored
before chains were n-ary reads back to the same chain and renders unchanged. An
engine opens a database on a thread of its own with a large stack. If even that is too
small for the deepest definition, the open fails with an error that says so and that
the catalog is not damaged. A statement that reads a definition back on a thread that
is too small, such as a DDL proving its canonical text, fails with `CS05004` instead.

**The engine checks its stack too.** Every recursive walk over a statement (the
session's system-relation scan, planning, evaluation, CHECK validation, and
binding a persisted definition) checks the stack before it descends, and recurses
once per level of the tree, never once per term of an `AND`/`OR` chain, whose terms
it iterates. A statement that runs any walk out of stack fails with `CS05004` as
described above. `LIKE` matching is iterative (#1111): its pattern length no
longer consumes stack per wildcard. Long matches observe statement cancellation.

## System-view matrix (C1)

All registered system relations participate in the supported N-way joins,
with each other or with stored tables, on either side. Aliases, three-part column
references, ambiguity checks and all supported SELECT operators use the same relation
binding. New registered system relations inherit joining without join-specific code.

The binder requests one immutable catalog image when it first resolves a system relation.
Every child query and INSERT source shares that image; no outer-AST prediction is needed.
Snapshot transactions supply their BEGIN-time image; ReadCommitted and automatic statements
capture on first system-relation binding. A stored-only statement needs no catalog capture.
A transactional `CREATE OR REPLACE FUNCTION` appears in that transaction's catalog image.
Derived tables, CTE bodies, UPDATE/DELETE subqueries, set operands and view bodies
use the same catalog image.

A scan of `USERS` checks ownership and reads one complete image of the current principals,
independent of the transaction's catalog snapshot. It returns rows in case-insensitive name order.

The every-relation conformance theory seeds a domain, an enum and a user. Its self-join
key is the first column of each relation except FUNCTIONS, TYPES and DOMAINS,
which use IS_SQL_DEFINED. For ENUM_LABELS the first column is TYPE_NAME.
For `USERS` it is `USER_NAME`. For the other relations the first column names the catalog.
Equality preserves each key's multiplicity:
for key groups of size k the self join yields the sum of k squared rows. Catalog-name keys
are constant within the database and therefore yield n squared rows. Function/type/domain
names are not constant and are deliberately not used as that cross-product key.

The SQL engine exposes the following virtual relations through ordinary `SELECT`,
including the wire protocol. View names require their schema and are
case-insensitive. `INFORMATION_SCHEMA` implements a subset of the views and columns
defined by ISO 9075-11. Engine-specific views live in `COHESION_SCHEMA`.
Columns below are listed in `SELECT *` order.

| Relation | Columns, in order | Rows |
|---|---|---|
| `INFORMATION_SCHEMA.TABLES` | `TABLE_CATALOG`, `TABLE_SCHEMA`, `TABLE_NAME`, `TABLE_TYPE` | Stored tables (`BASE TABLE`) and persisted user views (`VIEW`) in the current database |
| `INFORMATION_SCHEMA.VIEWS` | `TABLE_CATALOG`, `TABLE_SCHEMA`, `TABLE_NAME`, `VIEW_DEFINITION`, `CHECK_OPTION`, `IS_UPDATABLE` | Persisted canonical body; `NONE`, `NO` for every read-only view |
| `INFORMATION_SCHEMA.SCHEMATA` | `CATALOG_NAME`, `SCHEMA_NAME`, `SCHEMA_OWNER`, `DEFAULT_CHARACTER_SET_CATALOG`, `DEFAULT_CHARACTER_SET_SCHEMA`, `DEFAULT_CHARACTER_SET_NAME`, `SQL_PATH` | Persisted namespaces, including empty namespaces and dbo, from the statement's captured catalog. The SQL standard's `SCHEMA_OWNER` names a principal. The engine has no such principal, so the column is NULL. The default character set and SQL path are also NULL. |
| `INFORMATION_SCHEMA.COLUMNS` | `TABLE_CATALOG`, `TABLE_SCHEMA`, `TABLE_NAME`, `COLUMN_NAME`, `ORDINAL_POSITION`, `COLUMN_DEFAULT`, `IS_NULLABLE`, `DATA_TYPE`, `CHARACTER_MAXIMUM_LENGTH`, `CHARACTER_OCTET_LENGTH`, `NUMERIC_PRECISION`, `NUMERIC_PRECISION_RADIX`, `NUMERIC_SCALE`, `DATETIME_PRECISION`, `IS_IDENTITY`, `IDENTITY_GENERATION`, `IDENTITY_START`, `IDENTITY_INCREMENT`, `IDENTITY_MAXIMUM`, `IDENTITY_MINIMUM`, `IDENTITY_CYCLE`, `IS_GENERATED`, `GENERATION_EXPRESSION`, `DTD_IDENTIFIER` | One row per live table or view column. View names, types, domains and collations are frozen, and every view column reports IS_NULLABLE = YES without body binding. Ordinals start at one and have no gap where a table column was dropped. DATA_TYPE reports ARRAY for array columns. Scalar aliases report canonical identity and modifiers. COLUMN_DEFAULT renders resolved temporal and binary literal values with typed prefixes, including defaults declared as plain strings; other defaults retain canonical SQL |
| `INFORMATION_SCHEMA.ELEMENT_TYPES` | `OBJECT_CATALOG`, `OBJECT_SCHEMA`, `OBJECT_NAME`, `OBJECT_TYPE`, `COLLECTION_TYPE_IDENTIFIER`, `DATA_TYPE`, `CHARACTER_MAXIMUM_LENGTH`, `CHARACTER_OCTET_LENGTH`, `NUMERIC_PRECISION`, `NUMERIC_PRECISION_RADIX`, `NUMERIC_SCALE`, `DATETIME_PRECISION`, `DTD_IDENTIFIER` | One row per array column of a table or view. The type and modifiers describe the element. |
| `INFORMATION_SCHEMA.TABLE_CONSTRAINTS` | `CONSTRAINT_CATALOG`, `CONSTRAINT_SCHEMA`, `CONSTRAINT_NAME`, `TABLE_CATALOG`, `TABLE_SCHEMA`, `TABLE_NAME`, `CONSTRAINT_TYPE`, `IS_DEFERRABLE`, `INITIALLY_DEFERRED` | Primary keys, unique indexes/constraints, foreign keys, and explicit checks; the two timing fields report the declared foreign-key flags as `YES` or `NO`. Both are `NO` for every other constraint |
| `INFORMATION_SCHEMA.KEY_COLUMN_USAGE` | `CONSTRAINT_CATALOG`, `CONSTRAINT_SCHEMA`, `CONSTRAINT_NAME`, `TABLE_CATALOG`, `TABLE_SCHEMA`, `TABLE_NAME`, `COLUMN_NAME`, `ORDINAL_POSITION` | One row per primary, unique, or foreign-key column, in constraint order |
| `INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS` | `CONSTRAINT_CATALOG`, `CONSTRAINT_SCHEMA`, `CONSTRAINT_NAME`, `UNIQUE_CONSTRAINT_CATALOG`, `UNIQUE_CONSTRAINT_SCHEMA`, `UNIQUE_CONSTRAINT_NAME`, `MATCH_OPTION`, `UPDATE_RULE`, `DELETE_RULE` | Foreign keys with the referenced key identity; `MATCH_OPTION = 'NONE'`; update and delete rules report the stored `RESTRICT`, `CASCADE`, `NO ACTION`, `SET NULL` or `SET DEFAULT` action. Omitted SQL actions default to `NO ACTION` |
| `INFORMATION_SCHEMA.CHECK_CONSTRAINTS` | `CONSTRAINT_CATALOG`, `CONSTRAINT_SCHEMA`, `CONSTRAINT_NAME`, `CHECK_CLAUSE` | Explicit checks; `CHECK_CLAUSE` is the persisted canonical predicate (see [Persisted definitions are canonical](#persisted-definitions-are-canonical)) |
| `COHESION_SCHEMA.INDEXES` | `TABLE_CATALOG`, `TABLE_SCHEMA`, `TABLE_NAME`, `INDEX_NAME`, `COLUMN_NAME`, `ORDINAL_POSITION`, `IS_UNIQUE`, `IS_PRIMARY_KEY`, `PREDICATE`, `DIRECTION`, `NULL_PLACEMENT` | One row per key followed by one row per included column in declaration order. DIRECTION is INCLUDE for a payload column, DESC or NULL for a B-tree key, FULLTEXT with the configuration name for a full-text key, SPATIAL for geography, or SPATIAL (xmin ymin, xmax ymax) for geometry. NULL_PLACEMENT is LAST for ASC NULLS LAST, FIRST for DESC NULLS FIRST and NULL otherwise |
| `COHESION_SCHEMA.OBJECT_OWNERSHIP` | `TABLE_CATALOG`, `TABLE_SCHEMA`, `TABLE_NAME`, `OBJECT_TYPE`, `OBJECT_NAME`, `OWNER`, `OWNING_SCHEMA` | One row per table, view, index, SQL namespace, SQL-defined function overload, SQL-defined domain, enum type, and sequence. |
| `COHESION_SCHEMA.FUNCTIONS` | `FUNCTION_NAME`, `FUNCTION_KIND`, `PARAMETER_TYPES`, `PARAMETER_COUNT`, `RETURN_TYPE`, `VOLATILITY`, `NULL_BEHAVIOR`, `IS_BUILT_IN`, `IS_SQL_DEFINED`, `OWNER`, `OWNING_SCHEMA` | This Cohesion extension lists one row per function overload in the engine's catalog and one per special form. Built-ins come first in registration order. `FUNCTION_KIND` is `SCALAR`, `TABLE`, `AGGREGATE` or `SPECIAL FORM`. A SQL-defined set-returning function has kind TABLE and its canonical TABLE or SETOF declaration in `RETURN_TYPE`. The separate built-in table function registry has no rows here. `PARAMETER_TYPES` lists the parameter types (`TEXT ...` for a variadic tail, `*` for an aggregate called as `name(*)`, empty for none). `VOLATILITY` is `IMMUTABLE`, `STABLE` or `VOLATILE` for a scalar or SQL table function and NULL for an aggregate, which is never folded or admitted in a CHECK. `NULL_BEHAVIOR` is `RETURNS NULL ON NULL INPUT` or `CALLED ON NULL INPUT`. A special form's type, count, volatility and NULL-behavior columns are NULL. Native rows are frozen at engine build. SQL-defined rows come from the statement catalog image. |
| `COHESION_SCHEMA.TYPES` | `TYPE_NAME`, `BASE_TYPE`, `IS_DOMAIN`, `IS_SQL_DEFINED`, `OWNER`, `OWNING_SCHEMA`, `ALIASES` | Built-in types and domains plus SQL domains and enums in the catalog image |
| `COHESION_SCHEMA.ENUM_LABELS` | `TYPE_NAME`, `LABEL`, `POSITION`, `OWNER`, `OWNING_SCHEMA` | Enum labels in current sort order with one-based positions. |
| `COHESION_SCHEMA.USERS` | `USER_NAME`, `ROLE`, `LOGIN_KIND`, `ISSUER`, `SUBJECT`, `GROUP_ID`, `IS_DECLARED` | Owners see one row per user. Roles and login kinds use upper case. PASSWORD has no issuer, SUBJECT and GROUP have one identifier each. Absent fields are NULL. IS_DECLARED is YES or NO for the running program. |
| `COHESION_SCHEMA.DOMAINS` | `DOMAIN_NAME`, `BASE_TYPE`, `IS_SQL_DEFINED`, `OWNER`, `OWNING_SCHEMA` | Native domains and SQL domains in the catalog image |

Identifier, descriptive, expression, and `YES`/`NO` columns have shared type
`String`. Ordinals, lengths, precision, radix, and scale have shared type `Int64`;
their values are nonnegative, with one-based ordinals. `IS_NULLABLE`,
`IS_DEFERRABLE`, `INITIALLY_DEFERRED`, `IS_UNIQUE`, and `IS_PRIMARY_KEY` use
strings `YES`/`NO`. Every non-null catalog-name column names the current database.

`COLUMNS.DTD_IDENTIFIER` is the trailing column, the one-based live column
ordinal as text. Join on catalog, schema, name and identifier.

```sql
SELECT c.table_schema, c.table_name, c.column_name, e.data_type, e.numeric_scale
FROM information_schema.columns c JOIN information_schema.element_types e
  ON c.table_catalog = e.object_catalog AND c.table_schema = e.object_schema
 AND c.table_name = e.object_name AND c.dtd_identifier = e.collection_type_identifier;
```

`ELEMENT_TYPES.OBJECT_TYPE` distinguishes TABLE and VIEW. Its own
`DTD_IDENTIFIER` prefixes the collection identifier with `a`. PostgreSQL 16
reports TABLE for both kinds, retains dropped-column gaps and leaves element
modifiers NULL. Cohesion reports available scalar length, precision, radix and
scale using the same rules and uppercase type names as COLUMNS. Octet length
is NULL. For instance, TEXT has the name CHARACTER VARYING and BYTEA has the
name BINARY VARYING. This subset covers table and view columns only.

`COHESION_SCHEMA.FUNCTIONS` retains its columns. SQL parameter and result
declarations include the element type and `[]`. The new built-ins TO_JSON
and ARRAY_TO_JSON each report one ANY argument and a JSON result. The binder
requires an array for ARRAY_TO_JSON. Other system view shapes are unchanged.

In `OBJECT_OWNERSHIP`, `TABLE_SCHEMA` and `TABLE_NAME` are nullable strings.
The row source emits views first, then each table followed by its indexes, then
namespaces, function overloads, domains, and sequences. Each group follows the
captured catalog's order. Use `ORDER BY` for a particular sort across catalog images.

| `OBJECT_TYPE` | `TABLE_SCHEMA` | `TABLE_NAME` | `OBJECT_NAME` |
|---|---|---|---|
| `TABLE` | Table namespace | Table name | Table name |
| `VIEW` | View namespace | View name | View name |
| `INDEX` | Table namespace | Table name | Index name |
| `SCHEMA` | Namespace | NULL | Namespace |
| `FUNCTION` | NULL | NULL | Function name followed by its parenthesized `FUNCTIONS.PARAMETER_TYPES`, such as `adjust(INTEGER, CHAR(3))` |
| `TYPE` | NULL | NULL | Enum type name |
| `DOMAIN` | NULL | NULL | Domain name |
| `SEQUENCE` | Sequence namespace | Owning table name or NULL for a standalone sequence | Sequence name |

`OWNER` is `Schema` for objects provisioned by a script declared
on the database builder, and `Adhoc` for objects created by ordinary SQL.
`OWNING_SCHEMA` names the owning database, which can differ from the object's
SQL namespace, and is NULL for `Adhoc`. A sequence attached to a column through
identity, `SERIAL`, or `OWNED BY` inherits these values from its table. A standalone
sequence is `Adhoc`. Built-in functions and engine registrations have no ownership
row. Constraints are part of their table's definition and share its lock. Their
physical indexes, where present, have index rows.

`FUNCTIONS`, `DOMAINS`, and `TYPES` report the same ownership for SQL-defined objects.
`OWNER` and `OWNING_SCHEMA` are nullable strings and are NULL for built-ins, engine
registrations, and special forms. The trailing nullable text column `TYPES.ALIASES`
lists the other [type names](#type-names-the-sqltypenames-table) accepted by the parser,
separated by commas in a stable order. It is NULL for domains and built-in types
with no aliases. Spellings use their bare forms, so `FLOAT` appears on the `DOUBLE` row.

Ad hoc DDL that tries to change a schema-owned definition is subject to the
ownership check (`CS03066`). A secondary index created ad hoc on a schema-owned
table has its own `Adhoc` ownership and can be dropped ad hoc. A schema-owned
index refuses a direct ad hoc drop. On an ad hoc table, renaming an indexed
column rewrites a schema-owned index, and dropping the table removes it.
`INSERT`, `UPDATE`, `DELETE`, `MERGE`,
`TRUNCATE`, and `COPY TO STDOUT` can operate on schema-owned tables under their
ordinary statement rules. `ALTER SEQUENCE` checks the table's ownership for an
identity or serial sequence. Direct `DROP SEQUENCE` of either generator is refused
as a dependency (`CS03080`). `OWNED BY` checks ownership of the target table.
Dependency checks and the protection against dropping `dbo` also apply to ad hoc DDL.

`DATA_TYPE` uses canonical names for catalog type identities; it does not retain
the original alias spelling. For example, `INT`/`INTEGER` report `INTEGER`,
`DECIMAL`/`NUMERIC` report `NUMERIC`, and `CHAR` reports `CHARACTER` with its declared length; `VARCHAR`/`TEXT` report
`CHARACTER VARYING`. The remaining canonical names are `BOOLEAN`, `TINYINT`,
`SMALLINT`, `BIGINT`, `REAL`, `DOUBLE PRECISION`, `BINARY VARYING`, `DATE`,
`TIME`, `TIMESTAMP`, `TIMESTAMP WITH TIME ZONE`, `INTERVAL`, `UUID`, `JSON`, and
`JSONB`. Geography table columns with a subtype include the subtype and SRID
in `DATA_TYPE`. Other type parameters appear separately where catalog metadata retains them.
Unknown or inapplicable values are null; `CHARACTER_OCTET_LENGTH` is null because
the catalog stores no character-set byte bound. `COLUMN_DEFAULT` is the persisted
canonical expression as declared, including escaped quotes for string defaults (`DEFAULT
'it''s'` reports `'it''s'`, `DEFAULT +5` reports `5`), or null when absent.

Projection, aliases, parameters, `WHERE`, `ORDER BY`, `DISTINCT`, aggregation,
`LIMIT`, and `OFFSET` follow the engine's existing SELECT surface.
The supported subsets above apply equally to these relations. A client
can issue, for example:

```sql
SELECT COLUMN_NAME, DATA_TYPE, IS_NULLABLE
FROM INFORMATION_SCHEMA.COLUMNS
WHERE TABLE_NAME = 'orders'
ORDER BY ORDINAL_POSITION;
```

All relations are read-only. DML and supported table/index DDL targeting them,
including colliding `CREATE TABLE` statements and `IF [NOT] EXISTS` forms, fail
with `System view '<SCHEMA>.<VIEW>' is read-only.` The wire error code is
`ExecutionFailure`. Persisted user views execute through the same read-only relation path (#1124).
The snapshot rules, ISO-subset limitations, and the rationale for the Cohesion
extension relations are recorded in the
[SQL engine design](../../Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#virtual-system-relations-c1).

## Temporal operators (#1120)

TIMESTAMP and TIMESTAMPTZ support +/- day-time INTERVAL and subtraction from
either timestamp type to produce INTERVAL. DATE +/- INTERVAL produces TIMESTAMP;
DATE +/- integer produces DATE; DATE - DATE produces INTEGER days. INTERVAL supports
+/- INTERVAL and unary minus. Multiplication, division and remainder over temporal
operands are unsupported, including INTERVAL times a number. Literal, column and
parameter operands behave alike. TIMESTAMPTZ arithmetic checks range on the UTC
instant; it preserves the written offset when representable, otherwise uses +00:00.
Every other temporal arithmetic pair fails planning (CS02003), including empty
inputs; values outside years 1..9999 fail evaluation with CS02002.

DATE compares with TIMESTAMP/TIMESTAMPTZ at midnight; a zone-less TIMESTAMP reads
as +00:00 when meeting TIMESTAMPTZ, using #1110's normalization rule. Equal temporal
values have equal hashes in DISTINCT and GROUP BY. CASE/COALESCE promote calendar
alternatives to TIMESTAMP, or to TIMESTAMPTZ when an instant is an alternative.
Index bounds use the existing coercion check; a stable clock-derived bound uses
the same captured instant as residual predicates and projections.

## Expressions

Parameters follow the [shared parameter contract](../../Assimalign.Cohesion.Database.Language/docs/DESIGN.md#parameter-contract-1102).
`$name`, `@name`, `$_x`, `$1` and `@1` are accepted. The name is an identifier or
only ASCII digits; a bare sigil, `$1a`, `$١`, `@١` or `$1١` is CS00003 at the whole
reference. Sigils are interchangeable and caller
keys may have one leading sigil. Matching is ordinal and case-sensitive, regardless
of the caller dictionary's comparer. `$01` binds key `01`, not key `1`. Unused keys
are ignored; normalized duplicates fail with CS01023, including on BEGIN, COMMIT
and ROLLBACK, before transaction state changes. Unbound references fail
with CS01020 before any row is read or written, including empty inputs. SQL
GROUP BY compares parameter references by bare name. Operand `?` and `:name`
report CS00003 at their span and name the supported forms. A trailing stray `?`
keeps its generic message, and numbered question-mark placeholders such as `?1`
remain invalid. SQL recognizes `?`, `?|` and `?&` between expressions and
recognizes `@>` and `<@` alongside named or positional parameters. For example,
`a @> @p`, `a@>@p`, `@p @> a`, `a <@ @p` and `a<@@p` all use containment operators.
`a<@p` still compares `a` with the parameter `@p` using `<`. Put a space after
`<@` before a bare identifier or number. Each multi-character operator uses
contiguous punctuation. SQL `expr::type` uses the CAST target grammar and renders
as `CAST(expr AS type)`.
ParameterConformanceTests, ParameterBindingTests and SqlParameterWireTests cover
these rules without changing SQL request payloads.

| Precedence from lowest to highest | Binding |
| --- | --- |
| `OR`, then `AND` | Left |
| `NOT` | Prefix |
| `IS` tests and distinct predicates | Postfix tests and nonassociative binary predicates |
| `=`, `<>`, `<`, `>`, `<=`, `>=` | Nonassociative. A completed quantified comparison can feed a following comparison. |
| `[NOT] BETWEEN`, `[NOT] IN`, `[NOT] LIKE`, `[NOT] ILIKE`, `[NOT] SIMILAR TO` | Nonassociative, except completed IN forms |
| `ESCAPE` | Pattern predicate modifier |
| `\|\|`, bitwise operators including prefix `~`, JSON arrows, `@>`, `<@`, `&&`, `?`, `?\|`, `?&`, `~`, `~*`, `!~`, `!~*` | Generic operator level, binary forms associate left |
| Binary `+`, `-` | Left |
| `*`, `/`, `%` | Left |
| `^` | Left |
| `COLLATE` | Left |
| Unary `-`, `+` | Prefix |
| Postfix cast `::`, array subscript `[ ]`, primary expressions | Tightest. Parenthesize a cast result before subscripting it. |

This follows PostgreSQL's [operator precedence](https://www.postgresql.org/docs/16/sql-syntax-lexical.html#SQL-PRECEDENCE).
Compared with the earlier ladder, IS moves below comparison, BETWEEN/IN/LIKE
move above comparison, LIKE pattern and ESCAPE operands include concatenation,
concatenation moves below addition, and the lower BETWEEN bound admits restricted
comparison/distinct expressions as PostgreSQL b_expr does. Thus `a = b IS TRUE` tests `(a = b)`,
`a = b LIKE c` compares `a` with `(b LIKE c)`, `a IN (1) = TRUE` compares
the IN result, and `a IS DISTINCT FROM b = c` compares `a` with `(b = c)`.
Completed postfix tests can be followed by another operator (`a IS NULL = b`).
Binary predicates and comparisons do not chain at their own rung without
parentheses. Completed IN/NOT IN forms, with a list or subquery, can be followed by
another predicate: `1 IN (1) IN (TRUE)`, `1 IN (SELECT 1) IN (TRUE)` and
`1 NOT IN (SELECT 2) BETWEEN FALSE AND TRUE` operate on the first Boolean result
(gram.y:15632-15668). Unary signs bind above COLLATE:
`-a COLLATE binary` means `(-a) COLLATE binary`. NOT stays below predicates even
when its operand starts with EXISTS: `NOT EXISTS (q) IS TRUE` means
`NOT ((EXISTS (q)) IS TRUE)`. Renderer parentheses remain conservative: comparison operands and
IS operands retain their earlier grouping, and LIKE pattern/ESCAPE concatenations
remain parenthesized. Mixed arithmetic/concatenation trees may need additional
parentheses under the new ladder: `(a || b) + c` keeps its left grouping rather
than rendering the formerly ambiguous `a || b + c`. Format 26 gates this change
along with the newly storable predicates. Executable primary forms include literals, parameters,
column references, supported function calls, simple/searched `CASE`, and
parenthesized expressions and `CAST` within the conversion contract below.
Correlated and uncorrelated scalar subqueries and subquery predicates execute within the contract above.
SQL aggregates follow the grouping and aggregate contract below. Arithmetic result
types and the `CS02001`/`CS02002`/`CS02003` faults follow the arithmetic
contract above.
`IS [NOT] DISTINCT FROM`, `IS [NOT] TRUE/FALSE/UNKNOWN`, and `[NOT] LIKE ... ESCAPE`
execute as specified below. An expression nests at most 256
levels by default (configurable per engine within 32..4096), and its parentheses at
most as many pairs; a chain of `AND` (or `OR`) terms is one level however long, and
deeper text reports `CS00006` (see [Expression nesting limit](#expression-nesting-limit-1151)).

Prefix `~` is integer bitwise NOT. Infix `~` matches a regular expression.
`#` is integer XOR. `^` lowers to `POWER(left, right)` and takes the same
result type and errors as that function. Thus `-2 ^ 2` is 4, `2 ^ 3 ^ 2` is 64,
and `2 ^ -1` is 0.5. Exponentiation of exact operands with an integer exponent
returns DECIMAL. An approximate base with an integer exponent retains its type.
Other exponent types yield DOUBLE PRECISION. For example `0 ^ -1` reports
CS02002. PostgreSQL 16.15 returns the same three values above as DOUBLE PRECISION
for integer operands. Its NUMERIC overload returns NUMERIC for two NUMERIC operands,
including an integral-valued NUMERIC exponent. Cohesion follows its existing POWER
result-type rule in each case. Canonical SQL spells exponentiation as POWER.

## Regular expressions

The `~` and `!~` operators test whether a substring matches. The starred forms
`~*` and `!~*` ignore case. The negated forms invert the Boolean result.
The SQL parser recognizes adjacent punctuation, so `!` alone is a syntax error and
`!=` is inequality. PostgreSQL's symbolic LIKE aliases `~~`, `~~*`, `!~~`
and `!~~*` report CK00001. A compound regex operator in prefix position also
reports CK00001. Use `~ ~1` or `~(~1)` for two integer complements.
Both `a ~ -b` and `a ~-b` parse with a unary-minus right operand. PostgreSQL
scans the second spelling as a single operator named `~-`. A numeric right
operand in Cohesion fails the text type check.

| Supported ARE construct | Matching rule |
| --- | --- |
| Literal scalars, escaped punctuation, `.` | One Unicode scalar per atom, including supplementary characters. By default the dot matches LF. |
| `[abc]`, `[^abc]`, scalar ranges | A leading `]` and a hyphen at either edge are literals. Ranges use scalar code-point order. |
| POSIX bracket classes | `alnum`, `alpha`, `ascii`, `blank`, `cntrl`, `digit`, `graph`, `lower`, `print`, `punct`, `space`, `upper`, `word`, `xdigit`. |
| `\w`, `\d`, `\s`, `\W`, `\D`, `\S` | Word, digit, whitespace and their complements. Word includes underscore. |
| `^`, `$`, `\A`, `\Z` | Strict beginning and end of the string by default. A terminal LF is significant. |
| `\m`, `\M`, `\y`, `\Y` | Word start, word end, word boundary and non-boundary at Unicode scalar positions. |
| Groups, `(?:...)`, alternatives | Parentheses group subexpressions. Captures have no effect on a Boolean result. |
| `*`, `+`, `?`, `{m}`, `{m,}`, `{m,n}`, lazy suffix `?` | Bounds are inclusive. Lazy and greedy forms recognize the same strings. |
| `***:`, `***=`, leading `(?flags)` | ARE and literal directors. `i/c` select case sensitivity, `t/x` tight or expanded syntax, and `q` literal mode. |
| Newline flags | `s` selects the default. `n` (also `m`) treats LF as a line boundary and excludes LF from dot and negated classes. `p` changes dot and negated classes only. `w` changes line anchors only. |
| Character escapes | `\a`, `\b`, `\B`, `\e`, `\f`, `\n`, `\r`, `\t`, `\v`. Here `\b` is backspace and `\B` is a literal backslash. |

Unsupported constructs include backreferences, lookaround, conditional, atomic and
balancing groups, scoped option groups, BRE/ERE directors, collating elements,
equivalence classes, numeric character escapes and unknown alphanumeric escapes.
They report CS02085, as do malformed AREs. PostgreSQL prefers the leftmost-longest
matching alternative and .NET prefers the first alternative at that position.
The existence of a match is identical, including when one alternative is a prefix
of another. The match operators return only that Boolean result.

Character classification targets PostgreSQL 16.15 under C.UTF-8. Digits and hex
digits use ASCII. Case-insensitive literals use the pattern scalar's simple case
variants. For example `'é' ~* 'É'` and `'Σ' ~* 'ς'` are true, while
`'ς' ~* 'σ'` is false. The Arabic-Indic digit `٣` matches `\w` but does not
match `\d` in this locale. The engine uses the runtime's Unicode general categories and case data,
while PostgreSQL's locale provider supplies its own Unicode tables. In particular
U+0345 COMBINING GREEK YPOGEGRAMMENI is both alphabetic and lowercase in that
locale. Its general category is NonSpacingMark, so it matches neither class here.
Supplementary scalars occupy one regex position and combining marks have their own
position. The engine translates line anchors explicitly to preserve PostgreSQL's
default treatment of final newlines.

`subject [NOT] SIMILAR TO pattern [ESCAPE e]` matches the whole string.
`%` means zero or more scalars and `_` one scalar. Inside brackets they
are literals. Outside brackets, period, caret, dollar and backslash are
escaped for ARE matching. Vertical bar, groups and quantifiers have their
regular-expression meanings. PostgreSQL's `similar_escape_internal` groups
the whole pattern and the sections separated by up to two escaped double quotes.
The default escape is backslash, an empty string disables escapes, and an
unpaired trailing escape is discarded. ESCAPE accepts one Unicode scalar,
including a supplementary scalar. A longer escape reports CS02034. The translation
preserves PostgreSQL 16.15's handling of multibyte escapes inside brackets. For
example, with `ESCAPE '😀'`, `'[é]_'` matches `'é_'` because the translator
copies `é` without advancing its bracket position and treats the underscore literally.

All operands are text values. After binding, NULL in the subject, pattern or explicit
escape returns NULL. Constant patterns and escapes are validated during binding,
even on an empty input table. Thus `NULL ~ '('` reports CS02085 and
`x SIMILAR TO NULL ESCAPE 'ab'` reports CS02034. PostgreSQL 16.15 returns NULL
for both expressions. An explicit NULL escape suppresses translation
of the SIMILAR pattern. A non-text operand reports CS02087. The usual collation resolution
includes an explicit COLLATE on either operand. Conflicting peers report
CS02100 or CS02101 before the determinism check. A nondeterministic effective collation reports
CS02088. Binary collation admits these operators.

| Admission condition | Maximum |
| --- | --- |
| Original pattern length in UTF-16 code units | 1,024 |
| Syntax nodes | 256 |
| Group nesting | 32 |
| Numeric repetition bound | 255 |
| Product of nested repetitions | 255 |
| Members per class, counting each scalar of an explicit range and each named class once | 256 |
| Estimated automaton size | 10,000 |

Exceeding an admission limit reports CS02086, including rejection by the .NET
non-backtracking engine's construction guard. SQL enforces its expanded-tree
limit independently. The .NET 11 symbolic engine has a separate estimated NFA
threshold of 10,000 by default, configurable by the host through
`REGEX_NONBACKTRACKING_MAX_AUTOMATA_SIZE`. Constant patterns are admitted at
binding, before scanning rows. A computed pattern passes the same checks on
first use. A statement caches up to 32 compiled patterns within its memory grant.
Each evaluation charges `(input UTF-16 length + 1) × pattern work size`, with a
limit of 1,000,000 units (CS05099). Work size covers the original pattern length,
the expanded syntax estimate and the boundary symbols needed for assertions.
Cancellation is checked between evaluations. SQL format and wire layout retain
their current versions. The word `similar` retains its ordinary identifier spelling.

### Scalar regular-expression functions

The scalar functions use the ARE subset and admission limits above. They accept
positional arguments. The following signatures use `text` for TEXT (including
CHAR coerced to TEXT) and `int` for INTEGER. Brackets enclose optional trailing
arguments. They are immutable and strict. A NULL in any argument yields a
typed NULL.

| Call | Result | Default behavior |
| --- | --- | --- |
| `regexp_like(text, pattern [, flags])` | BOOLEAN | Whether any substring matches. |
| `regexp_replace(text, pattern, replacement [, flags])` | TEXT | Replace the first match. The fourth text argument holds flags. |
| `regexp_replace(text, pattern, replacement, start [, N [, flags]])` | TEXT | Begin searching at the integer fourth argument. A positive N replaces just that occurrence. Zero replaces all. An explicit N takes precedence over `g`. |
| `regexp_count(text, pattern [, start [, flags]])` | INTEGER | Number of non-overlapping matches, including empty matches. |
| `regexp_instr(text, pattern [, start [, N [, endoption [, flags [, subexpr]]]]])` | INTEGER | Start of the selected match or group. Returns zero when absent. |
| `regexp_substr(text, pattern [, start [, N [, flags [, subexpr]]]])` | TEXT | Selected match or group. Returns NULL when absent. |

The pattern, replacement and flags are text. Start, N, endoption and subexpr
are INTEGER arguments. TINYINT and SMALLINT widen to INTEGER. Signed integer
literals in the 32-bit range are accepted. A BIGINT expression requires an
explicit cast to INTEGER. Start and N default to 1. Endoption and subexpr default to 0.
The default flags are empty. Start always refers to the original string, so
starting later preserves anchor and word-boundary context. One position counts
one Unicode scalar. A surrogate pair occupies one position and a combining
mark occupies its own. For example, `regexp_instr('😀a', 'a')` returns 2.
Endoption 1 reports the first position after the selected text. An empty
match has equal start and end positions. After a nonempty match, scanning
continues at its end. After an empty match, scanning advances one scalar and
stops if the empty match was at the end. Thus `regexp_count('😀', '')` is 2.
A start one past the last scalar can find an empty match. A larger start finds
nothing. Missing occurrences leave the replacement subject intact.

Start below 1, N below 1 (below 0 for replacement), an endoption other than 0
or 1, and a negative subexpr report CS02090. A signature mismatch reports
CS01006. A quoted fourth argument to `regexp_replace` selects text flags,
even when it contains digits. Named notation is outside the supported surface.

#### Array and set results

| Call | Result |
| --- | --- |
| `regexp_match(text, pattern [, flags])` | TEXT[] for the first match, or SQL NULL when no match exists |
| `regexp_matches(text, pattern [, flags])` in FROM | One TEXT[] row for the first match, or all non-overlapping matches with `g`. No match gives no rows. |
| `regexp_split_to_array(text, pattern [, flags])` | TEXT[] of all fields, including the final field |
| `regexp_split_to_table(text, pattern [, flags])` in FROM | One TEXT row per field, in order |

The match forms give one element per capture. A group that did not
participate produces NULL. A group that matched zero characters produces
an empty string. Without captures the sole element is the whole match.
The split forms discard the separators and ignore their captures. A
nonempty separator at either end or adjacent to another separator leaves
an empty field. A zero-width separator at the beginning, end or immediately
after the previous separator is ignored. An empty pattern splits a nonempty
subject into Unicode scalars. An empty subject gives one empty field.
A NULL argument gives SQL NULL for a scalar call and no rows for a FROM
call. Both scans accept aliases, LATERAL and WITH ORDINALITY.

All four use the positional matching semantics and limits below. In
particular, `regexp_match('ab','a|ab')` gives `{a}` here and `{ab}` on
PostgreSQL 16. Array outputs share the 65,535-element limit and the
statement memory and work budgets.

| Flags | Effect |
| --- | --- |
| `c`, `i` | Case-sensitive (default) or case-insensitive matching. |
| `s` | Default. Dot and negated classes can consume LF. Anchors match only at the string ends. |
| `n`, `m` | Dot and negated classes exclude LF. Anchors also match before or after LF. |
| `p` | Dot and negated classes exclude LF. Anchors match only at the string ends. |
| `w` | Dot and negated classes can consume LF. Anchors also match at line boundaries. |
| `t`, `x` | Tight (default) or expanded ARE syntax. Expanded syntax skips unescaped whitespace and line comments outside bracket expressions. |
| `q` | Literal pattern, including any leading director or inline options. Case sensitivity still applies. Combining the final literal mode with expanded syntax or a newline mode other than `s` reports CS02085. |
| `b`, `e` | Select PostgreSQL basic or extended syntax. A final selection of either mode reports CS02089 because the engine parses ARE and quoted patterns. |
| `g` | All occurrences for the flags-only replacement form. Accepted with explicit N, which determines the occurrences. Also returns all rows of `regexp_matches`. Other functions report CS02089. |

Flags are case-sensitive and processed from left to right. The last choice in
each of the case, newline, spacing and grammar families applies. An unknown
letter reports CS02089. Inline ARE options can change the initial options
selected by a flags argument. In ordinary mode, `$` matches the true string
end even after a terminal LF. In line-anchor mode it can also match before LF.
For a subject consisting of `a` and LF, `regexp_instr` with the pattern `$`
returns 3 by default and 2 with `n`, as in PostgreSQL 16.

**Choosing among matches.** The earliest possible starting scalar wins in all
forms. At that start, alternatives are tried in written order and
each quantifier applies its own greedy or lazy preference. PostgreSQL instead
applies the longest or shortest preference of the *whole* expression, then of
its subexpressions in priority order. This can change every result that uses
the selected span, including the number of non-overlapping matches.
For example, over `'aa'` the pattern `'a|aa'` selects `'a'` twice here and
`'aa'` once in PostgreSQL. With mixed quantifiers, `'a+?a+'` over `'aaaa'`
selects four characters here and two in PostgreSQL. The Boolean result of
`regexp_like` only observes existence.

Positional functions refuse a further shape with CS02085 when the pattern uses
word-boundary or newline-sensitive line assertions. If a repeated body contains
an assertion, can match zero scalars, and can repeat at least twice, the internal
boundary markers could affect which iteration wins. For example, PostgreSQL
selects `a` for `regexp_substr('a', '(?:\m|a)*')`. The engine refuses that call.
`regexp_like` still admits it. Optional groups and bodies that must consume a
scalar, such as `(?:\ma)+`, retain their ordinary matching behavior.

**Captures.** Unescaped capturing parentheses are numbered from 1 by their
opening parentheses. `(?:...)` groups without capturing. Subexpr 0 selects
the whole match. PostgreSQL 16 also selects the whole match for subexpr 1
when the pattern has no capturing groups. A missing or nonparticipating group
returns zero from `regexp_instr` and NULL from `regexp_substr`. A participating
empty group produces a real position and an empty string. When a group can
participate on multiple iterations, the engine exposes its last successful
capture. For example, group 2 of `(a(b)?)+` on `aba` is `b` here. PostgreSQL
reports NULL because the group is absent on the last iteration.

In replacement text, `\&` inserts the whole match, `\1` through `\9` insert
numbered captures, and `\\` inserts one backslash. A missing capture inserts
empty text. Any other backslash sequence, including a trailing backslash, is
copied literally. The result of replacement is bounded at 1,048,576 UTF-16
code units. Exceeding the bound reports CS02002 before the append.

A fixed pattern and fixed flags are admitted when the function binds, including
on an empty table. When flags vary by row, only the raw pattern-length limit can
be checked up front because the flags can make the entire pattern literal. A
row-valued pattern is admitted on the first row that evaluates the strict call.
A known NULL argument suppresses the match. For row-valued arguments, a bad
fixed pattern can therefore surface before a row with a NULL subject is reached.
For calls returning a single Boolean, integer or text value, binding also
checks work and result size when all inputs are fixed. Array and set calls
use the executing statement's grant and read parameter values at execution.
PostgreSQL can skip evaluation entirely when a scan has no rows.

Collation comes from the ordinary call's arguments, including subject, pattern,
replacement and flags. The [collation rules](#collation-1025) apply across
the arguments. Conflicting explicit clauses report CS02100 and conflicting
declarations report CS02101. A nondeterministic effective collation reports
CS02088.
Like the other TEXT scalar functions, these calls trim CHAR padding during
coercion. To pass a text literal as a numeric control, cast it to INTEGER.
PostgreSQL may infer INTEGER for an untyped string literal in that position.

The 1,000,000-unit work limit applies to each invocation. Positional functions
start with the same input-length charge as the operators. Before searching again,
they also charge for input a previous match could have inspected beyond the next
start. For each processed nonterminal replacement escape they charge one extra
unit. Cancellation is checked between matches. The lexical profile lists
115 function names, including all four array and set regex forms, 115 keywords
and 102 clauses. The five scalar regex functions and `generate_series` use
ordinary identifier-call syntax, bringing execution coverage to 121 names.

## Distinct predicates, Boolean tests and LIKE ESCAPE (#1111)

`a IS DISTINCT FROM b` returns TRUE when exactly one operand is NULL, FALSE when
both are NULL, and otherwise the negation of equality. `IS NOT DISTINCT FROM`
is its complement. Both always return a non-NULL BOOLEAN. Non-NULL operands use
the same SqlValueComparer and effective collation as `=`: incompatible types
raise the same error, NaN equals NaN, and `'a' COLLATE case_insensitive IS NOT
DISTINCT FROM 'A'` is TRUE. Against a known value, IS NOT DISTINCT FROM can seek the
matching key, including NULL. IS DISTINCT FROM selects the other keys.

| Input | IS TRUE | IS NOT TRUE | IS FALSE | IS NOT FALSE | IS UNKNOWN | IS NOT UNKNOWN |
|---|---|---|---|---|---|---|
| TRUE | TRUE | FALSE | FALSE | TRUE | FALSE | TRUE |
| FALSE | FALSE | TRUE | TRUE | FALSE | FALSE | TRUE |
| NULL | FALSE | TRUE | FALSE | TRUE | TRUE | FALSE |

Truth tests require BOOLEAN or NULL. A statically non-Boolean operand, including
a supplied parameter, fails before rows are read with CS02003, even on empty
tables. All predicates participate in projections, WHERE, JOIN ON, HAVING, CASE,
ORDER BY, GROUP BY and correlated subqueries. CHECK rejects only FALSE, so
`CHECK (flag IS TRUE)` rejects NULL while `CHECK (flag)` accepts NULL.

`value [NOT] LIKE pattern [ESCAPE escape]` supports literal, parameter, column
and concatenated patterns and escapes. `%` matches any run, `_` one Unicode
scalar, and an escape quotes the next scalar literally. The escape is read
before wildcard recognition, even when the escape itself is `%` or `_`.
`'50%' LIKE '50!%' ESCAPE '!'` is TRUE, whereas `'500'` does not match it.
For valid patterns, NULL in any operand gives UNKNOWN; NOT LIKE complements the Boolean result.

The default escape is backslash and `ESCAPE ''` disables escaping, following
PostgreSQL and OQL. These intentionally depart from ISO's lack of an implicit
escape and refusal of an empty escape. An escape may precede any scalar (including
an ordinary letter), also following PostgreSQL. A nonempty escape must contain
exactly one Unicode scalar; a longer string or trailing pattern escape raises
CS02034 (SQLSTATE 22025), naming ESCAPE. Constant and supplied-parameter
patterns/escapes, including their concatenations, are validated during binding,
before any row, and compiled once. Dynamic operands are validated when evaluated.
A NULL escape is checked before escape-length validation. Eager constant escape
validation is a deliberate divergence from PostgreSQL: PostgreSQL reports a
trailing escape only when matching reaches it, and a NULL operand returns NULL
without matching (like_match.c:162-168,247-252). Here invalid fixed patterns fail
during binding even for a NULL matched value; dynamic NULL operands still give NULL.

The matched value, pattern and ESCAPE operand all participate in effective collation
resolution, including an explicit COLLATE on ESCAPE. Tokenization reads raw escapes
and wildcards before collation normalization;
only literal comparisons are normalized. Wildcards advance over the original input
scalars, including combining marks and scalars whose normalized spelling expands
(like_match.c:193-221). Case folding or accent removal therefore cannot
change an escape into a wildcard or erase it. All three collations support scalar
escapes and scalar `_`; CHAR left operands keep their stored padding while CHAR
patterns use their text conversion. The iterative matcher observes the executing
statement's cancellation token inside row-time matching. Search takes O(input × pattern)
work. Binary and case-insensitive matching keep only the last `%`.
Accent-insensitive matching keeps the first visited boundary inline per
token, expanding to at most
tokens × (input length + 1) bits when additional starts arrive.
Accent-insensitive literals map normalized ends to original scalar boundaries and
coalesce ignored-mark continuations.
Constant patterns are cached in the bound node; dynamic patterns compile per
evaluation. No Regex, reflection or runtime
expression compilation is used. PostgreSQL anchors: `like_match.c:162-168,428-453,473-476`
and `parse_expr.c:2541-2560,3085-3105`.

These forms are storable in CHECK, parenthesized DEFAULT, domain definitions,
SQL function bodies and views. Canonical CHECK text is exposed by
INFORMATION_SCHEMA.CHECK_CONSTRAINTS. SQL record-space format 57 refuses older files;
there is no upgrade reader. No named clause is added; the profile count does not change.
ESCAPE and UNKNOWN stay contextual. ISNULL and NOTNULL are recognized in
postfix position and refused with one CK00001; explicit AS aliases and ordinary
identifier positions keep their meaning. Ordinary identifiers `ilike` and `similar` retain their canonical spelling.
IS OF and IS NORMALIZED report
one CK00001 at the operator. Missing FROM/comparands or ESCAPE operands remain
CS00003 at the offending or missing token. Adjacent `<-` is less-than followed by a unary minus operand (#1647).

## ILIKE and postfix casts (#1721, SQ-O1)

ILIKE and NOT ILIKE use LIKE's precedence, ESCAPE rules, NULL behavior and
bounded cancellable matcher. Escape recognition happens before case mapping. Binary is
deterministic: ILIKE lowercases both operands with SQL LOWER's own ToLowerInvariant()
mapping, then matches ordinally, following PostgreSQL's builtin C.UTF-8 rule. That mapping
comes from the .NET globalization implementation and is not pinned to Unicode 17.0.
Thus sigma Σ and final sigma ς remain distinct, as do long s ſ and s; É matches é,
ΟΣ matches οσ, and the Kelvin sign K matches k as LOWER does.
case_insensitive and case_accent_insensitive are nondeterministic. PostgreSQL
refuses ILIKE under nondeterministic collations; Cohesion extends it to match
case-insensitively under each collation's own equality. The two index-backed insensitive
collations retain their pinned transforms, including accent removal for the latter.
The database default, column and explicit
COLLATE candidates resolve exactly as for LIKE, including ESCAPE and subquery collations.
For example 'É' COLLATE binary ILIKE 'e' is FALSE, while the same expression under
case_accent_insensitive is TRUE. No invariant uppercasing overrides these choices.
CS02034 reports invalid escapes in both forms. Fixed patterns compile once.
Dynamic patterns compile when evaluated.

expr::type accepts every CAST target, including modifiers, multiword names and quoted
domains. It binds tighter than unary signs and all binary operators and chains left to
right: -x::TEXT::INT means -CAST(CAST(x AS TEXT) AS INT). Canonical rendering always
uses CAST. The existing CAST admission and CS02 failures also apply, including the existing
CHECK restriction on casts. Direct +numeric remains the existing literal alias when no
postfix cast follows, keeping +1 and ORDER BY +1 unchanged. Both `+1::TEXT` and
`+ 1::TEXT` apply unary plus to CAST(1 AS TEXT) and fail with CS02003, just like the
minus forms; +1::INT is 1. Other types require contiguous ::; the previously accepted
REGCLASS separated-colon spelling remains available. ILIKE remains contextual; ordinary
identifiers and stored canonical text are unchanged, so neither the SQL nor the
compiled-schema format changes.
PostgreSQL references: src/backend/parser/gram.y:904-914 and
src/backend/utils/adt/like.c:186-221 (determinism admission and LOWER before matching).

## CASE, COALESCE, GREATEST and LEAST common types

CASE considers ELSE first, then the THEN arms in order. COALESCE, GREATEST and LEAST
consider their arguments from left to right. The same rule applies in every query
position and persisted definition. Unknown strings and NULLs adopt the declared
alternatives' type. All-unknown sets resolve to TEXT. Array alternatives use the same
rule for their element type. For example, COALESCE(ARRAY[1], ARRAY[2::BIGINT])
returns a BIGINT array containing 1.

NULLIF uses equality and returns its first operand or NULL. PostgreSQL can promote
the first operand to match an equality operator. For example, NULLIF(1::INT, 2.5)
returns INTEGER here and NUMERIC in PostgreSQL. A bare integer in a standalone
NULLIF keeps the engine's BIGINT literal representation. An untyped first NULL
can retain Null metadata. An array keeps the element type of the first operand,
and an untyped NULL there takes that of the second. The comparability check
refuses two arrays of different element types with CS01006, and it can refuse a
string literal paired with a number or Boolean.

Parameters take their type from their value. A NULL-valued parameter is untyped,
like PostgreSQL's unknown. A typed ANYELEMENT argument determines an application
function's polymorphic result type. For example, CAST(@p AS BIGINT) supplies BIGINT
even when @p is NULL. With no typed element argument the result stays unresolved.
A common-type expression containing such a result refuses at planning with CS02080
(PostgreSQL 42804), including in a skipped branch. Unsupported CLR parameter values
in alternatives also refuse with CS02080.

The planner retains an unresolved result through computed expressions, including
arithmetic, ROUND, FLOOR, CEIL, CEILING, POWER and MOD. It also follows the result
through grouping and window slots, scalar subqueries, derived tables, CTEs, views
and output aliases. A built-in's own result type cannot supply the missing argument
type of an inner application call.

COALESCE(NULL * TRUE,2) returns INTEGER 2 here versus PostgreSQL 42883.
Scalar subqueries, derived columns and native MIN/MAX can supply an untyped NULL.
COALESCE((SELECT NULL),2), COALESCE(v,2) FROM (SELECT NULL AS v) q,
COALESCE(MIN(NULL),2) and COALESCE(MAX(NULL),2) return INTEGER 2 here. PostgreSQL
resolves the inner NULL to TEXT and refuses the combination with 42804. A nested
all-unknown CASE or COALESCE resolves to TEXT in both engines, including in a grouped
projection.
COALESCE(-NULL,2) returns INTEGER 2 here versus PostgreSQL 42725.
COALESCE(+NULL,2) has INTEGER metadata here versus PostgreSQL DOUBLE.
COALESCE(ABS(NULL),2) has DOUBLE metadata in both engines.
Declared alternatives use built-in implicit conversions only; explicit-only and
application-registered casts do not participate. Unknown literals use built-in input
conversion. Compatible numeric alternatives widen through
the signed integer widths, Decimal, Real and Double, in that order; Real/Double therefore
win over Decimal. Calendar alternatives widen to TIMESTAMP or TIMESTAMPTZ. Existing mixed
CHAR/TEXT and CHAR/VARCHAR behavior remains TEXT in either order, a recorded departure
from PostgreSQL. Its string types cast implicitly to each other, so the first non-TEXT
candidate wins (pg_cast.dat:314-325; parse_coerce.c:1428-1440, with CASE's ELSE first).
Consequently COALESCE(c4,t) = 'a ' for CHAR(4) c4='a' and TEXT t is TRUE in PostgreSQL
and FALSE here: bpchar comparison ignores trailing padding, while TEXT retains it.
No new implicit conversion between categories is added.
Incompatible declared alternatives, including INTEGER/TEXT and JSON/JSONB, refuse with
CS02080 before any row is read (42804 for category mismatch; 42846 for unavailable implicit
conversion). Unknown input conversion happens while binding,
including skipped alternatives: invalid numeric/Boolean text is CS02022 (22P02), and a
numeric value outside the selected type is CS02002 (22003). Each alternative converts at
its own node before an enclosing cast, function, comparison, grouping key or ordering key.
Overload selection, native function arguments and result metadata use the resolved type.
A typed NULL can determine a numeric output type for a function called on NULL input.
If the function returns text, the implicit conversion fails with CS02011 in plain
queries, grouped queries and grouping sets, including after spill.

Creation binds column DEFAULTs, table/domain CHECKs, view bodies, SQL function bodies and
partial-index predicates before publication. Thus CREATE TABLE defaulted
(n INT DEFAULT (COALESCE(1, 'x'))) and CHECK (COALESCE(n, 'x') > 0) refuse with CS02022;
PostgreSQL 17 observes 22P02 for both. Domain DEFAULTs remain literal-only (CS03301);
Both generation kinds admit immutable CASE arms. ALTER DOMAIN, function
replacement and expression indexes retain their existing restrictions. ALTER COLUMN TYPE rebinds affected CHECKs/defaults, dependency
checks refuse dropping a called function, and view replacement preserves existing column
signatures. Valid mixed alternatives retain values, metadata and constraint refusals across
file reopen. Views retain their declared output contracts.
If a stored query rebinds to a different type, reading the view fails with CS01009.
The catalog continues to expose the frozen column type.

Reference: PostgreSQL src/backend/parser/parse_coerce.c:1346-1456 and
parse_expr.c:1735-1768,2244-2257. The executed PostgreSQL 17.11 corpus covers 1,936 ordered
pairs and branch selections, including NULL/unknown alternatives; eight CHAR/TEXT cases
follow the recorded departure above and the remaining 1,928 match values/types or refusals.
The refused pairs include 1,232 PostgreSQL 42804 and 72 PostgreSQL 42846 outcomes; both
use the single CS02080 alternative-type refusal. The issue named JSON/JSONB as 42804,
but PostgreSQL 17.11 observes 42846 for that pair.

## JSON access (#1722, SQ-N1)

JSON and JSONB support left-associative member/element extraction at PostgreSQL's
ordinary operator precedence, shared with concatenation and bitwise operators:

| Form | Result |
| --- | --- |
| `doc -> text` | Last matching object member, retaining the input JSON/JSONB type |
| `doc -> integer` | Array element, zero-based; negative indexes count from the end |
| `doc ->> text` / `doc ->> integer` | Extracted text; JSON strings are unquoted and unescaped |

Missing members, out-of-range indexes and wrong container kinds return SQL NULL.
The owner's wrong-container rule includes every scalar JSONB root. The local PostgreSQL
implementation indexes its internal scalar wrapper at 0/-1 (jsonb.h:94-102,
jsonfuncs.c:939-1005, jsonb_util.c:472-492); this deliberate exception follows the
owner's explicit non-array NULL rule instead of that storage-wrapper behavior.
JSON null remains JSON `null` under `->` and becomes SQL NULL under `->>`.
A SQL NULL input or selector yields SQL NULL. Chaining works, for example
`doc -> 'a' ->> 'b'`. SMALLINT selectors widen to INTEGER; BIGINT selectors
are refused, including typed NULLs. Signed integer literals fitting INTEGER retain
that selector signature; computed BIGINT expressions require an explicit INTEGER cast.
TINYINT selectors also require an explicit INTEGER cast in this surface.
The left operand must be declared JSON/JSONB (use CAST for character or polymorphic input).
An unresolved NULL left operand cannot choose between those signatures and is CS01067;
CAST(NULL AS JSON/JSONB) propagates SQL NULL. Untyped NULL result alternatives adopt
a surrounding CASE/COALESCE JSON result type.
CASE/COALESCE in every scalar position share one common SQL type resolver (#1788);
JSON operands and selectors (including IS JSON) use it before selecting an arrow overload. Untyped string and NULL literals adopt declared
alternatives; all-unknown sets resolve to TEXT. Declared INTEGER and TEXT alternatives, or
JSON and JSONB alternatives, refuse with CS02080 before reading input rows. PostgreSQL reports
42804 for different categories and 42846 for JSON/JSONB and other uncoercible user-type pairs.
Unknown literals undergo input conversion during binding, including skipped alternatives;
invalid text retains CS02022. The resolved type, rather than the selected runtime value,
chooses member lookup or indexing. PostgreSQL parse_expr.c:1742-1763,2244-2255 and
parse_coerce.c:1357-1456 define these rules. Consecutive arrows validate one document and
serialize only the final value; CAST or another intervening expression ends that chain.
Duplicate keys select the last occurrence, including escaped-equivalent names.
Member lookup is ordinal. Text extraction inherits a text selector's collation;
without one its output uses the database default (parse_collate.c:577-750).
JSON extraction preserves the selected raw spelling, including member order and duplicate keys.
JSONB extraction returns the selected value in its stored canonical spelling.
Malformed stored/access input fails with CS02078, independently of a missing result.
An invalid Unicode member selector also fails with CS02078 when looking up an object member.
Extraction decodes Unicode escapes throughout the document and refuses unmatched
surrogates and \u0000, as PostgreSQL's get_worker does.

### JSONB spelling and structural comparisons

The typed literal `JSONB '{"a":1}'` is equivalent to `CAST('{"a":1}' AS JSONB)`.
A JSONB cast or assignment accepts one complete JSON value at a maximum nesting depth of
128. The engine decodes string escapes, including a high/low surrogate pair, and rejects
unpaired surrogates and `\u0000` anywhere in the document. Each object keeps the last value
for each decoded key, including nested objects. It orders the surviving keys first by UTF-8
byte length and then by unsigned UTF-8 bytes. Output uses a space after every comma and
colon, with no other whitespace outside strings. For example, `{"long":0,"b":1,"b":2}`
becomes `{"b": 2, "long": 0}`. Quotes, backslashes, backspace, form feed, newline, carriage
return and tab use their short escapes. Other characters below U+0020 use lowercase
four-digit escapes. Other Unicode characters and forward slashes appear literally.

Numeric input retains every significant digit as decimal text. Moving the decimal point
by the signed exponent removes exponent notation. The resulting scale is the greater of
zero and the input fractional digit count minus the exponent. For example, `1e+0002`
becomes `100`, `1.50` stays `1.50`, `-0` becomes `0`, and `-0.0` becomes `0.0`.
These rules also apply outside the SQL DECIMAL range. The maximum absolute exponent is
1,073,741,823 before expansion. At most 131,072 integral digits are allowed in a nonzero
result and its fractional scale is at most 16,383, including zero. Exceeding a numeric
bound raises CS02084. Normalization also has a 64 MiB per-value work-memory budget (CS05094).

Compare two JSONB values by applying the following rules in order.

1. At the document root, an empty array precedes every other JSONB value, including JSON
   null and an empty object. Two empty arrays compare equal.
2. For different kinds, ascending order is JSON null, string, number, Boolean, array,
   object. Inside another container this rule also applies to empty arrays. Thus `[[]]`
   follows `[null]`. SQL NULL has the separate NULL placement of the SQL expression.
3. Two JSON nulls compare equal. False precedes true. Compare decoded strings by unsigned
   UTF-8 bytes, with a shorter prefix first. Use this same string rule for comparing keys
   from two objects. PostgreSQL uses the database default collation for these string
   comparisons. Cohesion always uses binary UTF-8 order, matching PostgreSQL with C
   collation, even when the database text collation is case-insensitive.
4. Compare numbers by exact mathematical value, including numbers outside DECIMAL range.
   Compare signs first. For two positive numbers compare the position of the first nonzero
   digit relative to the decimal point, then the significant digits left to right, treating
   missing trailing digits as zeros. Reverse the magnitude comparison for two negative
   numbers. Ignore fractional trailing zeros and zero's sign for comparison. Therefore `1.0` and
   `1.00` compare equal while their stored text retains its individual scale.
5. Compare arrays by element count first. For equal counts, compare corresponding elements
   from left to right, applying the same rules recursively.
6. Compare objects by surviving pair count first. For equal counts, visit pairs in their
   stored key order. Compare the current keys, then their corresponding values before
   proceeding to the next pair. Equal counts and equal components give equality.

Equality, hashing, ordering, grouping, DISTINCT, joins, set operations, uniqueness checks and index
seeks use this structural order. GROUP BY and DISTINCT can return a stored spelling from
their input equivalence class. They keep the first representative encountered by the
execution plan. PostgreSQL also permits an input representative, with its choice depending
on its plan. WHERE equality and range bounds can use a JSONB index regardless of the scale
in the search value. The structural key cannot reconstruct display scale. SQL format 57
stores the normalized text and the new index key bytes. Older files, including format 41,
are refused with CS06041. InMemory and TCP deliver JSONB as canonical UTF-8 in the existing
binary cell. JSON keeps its raw text and its engine-defined text comparison with the
effective collation. PostgreSQL has no ordinary JSON equality operator.

These rules follow PostgreSQL 16.15. [Container and scalar comparison and object ordering](https://github.com/postgres/postgres/blob/7d3e000c5961a544302072058a1184e9a588837b/src/backend/utils/adt/jsonb_util.c#L193-L306) · [Numeric input and JSONB output](https://github.com/postgres/postgres/blob/7d3e000c5961a544302072058a1184e9a588837b/src/backend/utils/adt/jsonb.c#L390-L620) · [String escaping](https://github.com/postgres/postgres/blob/7d3e000c5961a544302072058a1184e9a588837b/src/backend/utils/adt/json.c#L1635-L1694).

### JSONB containment and existence

| Form | Result |
| --- | --- |
| `doc @> candidate` | The JSONB document contains the JSONB candidate |
| `candidate <@ doc` | The JSONB candidate is contained in the JSONB document |
| `doc ? key` | The JSONB document has the text key or string at its root |
| `doc ?\| keys` | The JSONB document has at least one of the supplied keys |
| `doc ?& keys` | The JSONB document has all of the supplied keys |

All five return BOOLEAN and propagate SQL NULL from either operand. For
containment, an object matches each right-hand key and recursively contains its
value. An array matches each right-hand array element against any containing
element. Order and duplicates are irrelevant, and the same left element can
match more than one right element. An array can also contain a scalar at the
root by matching an immediate element. Nested comparisons require matching
kinds, so `JSONB '{"a":[1]}' @> JSONB '{"a":1}'` is false. Scalar containment
requires equality within the same kind. Numbers compare by exact numeric value,
and strings compare by their decoded code points. JSON null is a scalar value
distinct from SQL NULL. [PostgreSQL 16.15 `jsonb_op.c`](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/utils/adt/jsonb_op.c#L19-L149) · [PostgreSQL 16.15 `JsonbDeepContains`](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/utils/adt/jsonb_util.c#L1057-L1295).

Existence checks object keys, string elements of root arrays and root string
scalars. Matching is case-sensitive, uses the decoded Unicode spelling and
ignores SQL text collation. Key matches do not descend into containers or
inspect object values. `?` accepts TEXT and CHAR with the ordinary CHAR-to-text
trailing-space rule. For `?|` and `?&`, use `TEXT[]` such as `ARRAY['a','b',NULL]`.
Character arrays use the ordinary conversion to text. The engine also accepts
its JSONB-array form, such as `JSONB '["a","b",null]'`. Null entries are skipped,
so an empty or all-null array yields false for `?|` and true for `?&`.
A non-array JSONB value or entries other than strings and JSON null raise CS02055.
Array operands to `@>` and `<@` follow the [SQL array rules](#one-dimensional-arrays).

JSONB positions follow the ordinary JSONB comparison rule. A literal of SQL
type TEXT or a value of type JSON requires an explicit conversion to JSONB.
Use a JSONB typed literal, a cast, a JSONB column or another expression that
returns JSONB. For example, `CAST(@document AS JSONB) @> CAST(@candidate AS JSONB)`
accepts two text parameters. PostgreSQL can infer JSONB for an untyped string literal in
these positions. Wrong SQL operand types raise CS02055. A typed SQL NULL must
have an accepted operand type.

The operators associate left on the same generic rung as `||`, the JSON arrows
and binary bitwise operators. They bind more tightly than comparisons and less
tightly than binary addition and subtraction. Thus `doc ? a || b` groups as
`(doc ? a) || b`. The PostgreSQL 16.15 scanner classifies all these spellings
as `Op`, and the grammar places `Op` and `OPERATOR` on one left-associative rung.
[PostgreSQL 16.15 `scan.l`](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/parser/scan.l#L372-L382) · [PostgreSQL 16.15 `gram.y`](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/parser/gram.y#L840-L866).

The existing expression rules apply to CHECK, generated columns, defaults,
views, partial-index predicates and SQL function bodies. CHECK declarations
follow the dialect's cast restrictions and can use JSONB columns or immutable
functions that return JSONB. The operators evaluate as residual predicates.
An identical bound predicate can establish
partial-index membership when an ordinary key comparison supplies seek bounds.
A stronger containment condition supplies no implication proof.
One use of an operator may take 1,000,000 steps to read its documents and to
search them. Its memory counts for the statement. CS05094 reports both limits.
The search observes cancellation, and the JSONB admission limit of 128 levels
applies.

### IS JSON

`expression IS [NOT] JSON [VALUE | ARRAY | OBJECT | SCALAR] [WITH UNIQUE [KEYS] | WITHOUT UNIQUE [KEYS]]`
accepts character, JSON and JSONB input. VALUE is the default and includes JSON null.
SCALAR includes strings, numbers, Booleans and JSON null. An operand must match the
specified kind. SQL NULL yields SQL NULL even under NOT. A SQL BOOLEAN operand raises the
existing signature error CS01067. The text values `'true'` and `'false'` each satisfy SCALAR.

Without a uniqueness requirement, text and JSON need only be syntactically valid. WITH
UNIQUE KEYS also decodes all string escapes and requires distinct member names in each
object, including objects inside arrays. Different objects can reuse a name. Keys match
by their decoded spelling, so `"A"` and `"\u0041"` in one object are duplicates. Invalid
text, a kind mismatch, an invalid decoded escape under WITH UNIQUE KEYS, or a duplicate
under that option yields FALSE. NOT reverses the Boolean result. For example,
`'{"x":1,"x":2}'::JSON IS JSON WITH UNIQUE KEYS` is false. Casting the same text to
JSONB first makes the predicate true. Canonical rendering writes the kind, including
VALUE, and writes WITH UNIQUE KEYS when required. It omits the equivalent default
WITHOUT UNIQUE KEYS. Both forms also accept the optional noise word KEYS. The uniqueness
scan is bounded by the input length and the 128-level depth limit, keeping a set of names
for each open object. A normalized JSONB operand needs only a root-kind check.
[PostgreSQL predicate evaluation](https://github.com/postgres/postgres/blob/7d3e000c5961a544302072058a1184e9a588837b/src/backend/executor/execExprInterp.c#L4099-L4177) · [Unique-name validation](https://github.com/postgres/postgres/blob/7d3e000c5961a544302072058a1184e9a588837b/src/backend/utils/adt/json.c#L1686-L1787).

### JSON casts and assignments

Explicit casts from JSON/JSONB to BOOLEAN require a JSON Boolean. Numeric targets
(TINYINT, SMALLINT, INTEGER, BIGINT, REAL, DOUBLE PRECISION, NUMERIC) require a JSON
number, accept exponent notation and use the destination's range/precision rules.
Integer casts round midpoint ties away from zero, following PostgreSQL numeric_int*.
Floating casts normalize numeric zero to positive zero, including JSON -0.0
(numeric.c:4576-4611,4675-4715,11871-11875).
JSON null converts to SQL NULL for these scalar casts. Other kinds, including arrays,
objects and numeric-looking JSON strings, fail with CS02079. Range failures retain
CS02002; cast-input syntax failures retain CS02022. TEXT/CHAR casts continue to serialize
JSON (a string retains its JSON quotes, and arrays/objects serialize as JSON).

Every JSON/JSONB column assignment now validates one complete JSON value, including
DEFAULT, UPDATE and INSERT SELECT; malformed assignment input fails with CS02078
and rolls back the statement. The existing strict UTF-8/depth-128 policy is shared by
access and assignment; IS JSON returns FALSE when that limit or encoding is invalid.
These checks apply to embedded writes and writes through a client session. Invalid operand signatures are CS01067 (42883),
checked before rows, including all CASE/COALESCE result alternatives.
Identical JSON conjuncts can prove partial-index eligibility, including IS JSON kind,
negation and key uniqueness. Different source/selector types, keys and arrow forms do not provide that proof.

PostgreSQL references (local clone): src/backend/utils/adt/jsonfuncs.c:886-1005,
1105-1116,1160-1296; src/backend/utils/adt/jsonb.c:1819-2006;
src/backend/executor/execExprInterp.c:4811-4892; src/backend/parser/gram.y:904,
15368-15371,15753-15787. The [PostgreSQL JSON operator documentation](https://www.postgresql.org/docs/18/functions-json.html)
also records extraction NULL and negative-index behavior.
### SQL/JSON path functions (#1722, #1798)

SQL format 33 introduced the contextual function names and quoted ordinary-call
rendering. Format 32 and earlier files were refused before expression loading.
Compiled schema v11 and JSONB storage bytes were unchanged. Current format 43
also stores paths with predicates and PASSING in the existing canonical SQL
fields. Quoted names such as `"json_value"`
remain ordinary function calls (PostgreSQL gram.y:16017-16027,16576-16633).

The three contextual functions are measured profile clauses. Their names and clause
words add no lexical reservation, preserving older identifiers and canonical expressions.

- `JSON_VALUE(context, path [PASSING expr AS name [, …]] [RETURNING type] [behavior ON EMPTY] [behavior ON ERROR])`
  returns one scalar. Its default type is TEXT, strings are unquoted, Boolean text is
  PostgreSQL's `t`/`f`, and JSON null becomes SQL NULL. Objects, arrays and multiple
  items are errors. A numeric JSON string can convert through the RETURNING type's
  input conversion; integer input refuses decimal/exponent spelling, including
  `12.0`, rather than rounding it. JSON numbers normalize first (`1e2` becomes 100),
  whereas JSON strings retain their spelling (`"1e2"` fails integer input).
  Built-in BOOLEAN input accepts PostgreSQL's unique true/false/yes/no prefixes,
  on/off and 1/0 (bool.c:29-116); application cast overrides still apply.
  Exact built-in JSON/JSONB RETURNING types serialize the scalar. Domains over them,
  including domains without CHECKs, use scalar input coercion: the unquoted `hello`
  from `JSON_VALUE('"hello"', '$' RETURNING json_domain)` is invalid JSON and reaches
  the default NULL ON ERROR (parse_expr.c:4727-4733; execExprInterp.c:4977-4990,5016-5035).
- `JSON_QUERY(context, path [PASSING expr AS name [, …]] [RETURNING type] [WITHOUT [ARRAY] WRAPPER |
  WITH [CONDITIONAL | UNCONDITIONAL] [ARRAY] WRAPPER] [{KEEP | OMIT} QUOTES
  [ON SCALAR STRING]] [behavior ON EMPTY] [behavior ON ERROR])` defaults to JSONB,
  WITHOUT WRAPPER and KEEP QUOTES. One scalar (including JSON null), object or array
  succeeds without a wrapper. CONDITIONAL wraps multiple items only; UNCONDITIONAL
  wraps every nonempty sequence. Empty sequences reach ON EMPTY even WITH WRAPPER.
  OMIT QUOTES requires WITHOUT WRAPPER. With a JSON/JSONB target it reparses the
  unquoted string: `"12"` becomes JSON number 12; `"x"` is a conversion error.
- `JSON_EXISTS(context, path [PASSING expr AS name [, …]] [{TRUE | FALSE | UNKNOWN | ERROR} ON ERROR])` returns
  BOOLEAN, defaults to FALSE ON ERROR, and treats JSON null as an existing item.

VALUE and QUERY default to NULL ON EMPTY and NULL ON ERROR. Both accept ERROR, NULL
and DEFAULT expression for either clause; QUERY also accepts EMPTY [ARRAY] and EMPTY
OBJECT. ON EMPTY precedes ON ERROR and each appears at most once. DEFAULT may contain
parameters, scalar calls and operators, but no columns, subqueries, aggregates or windows.
Unknown string defaults convert during binding, including unused defaults.
Boolean defaults honor the assignment cast selected during binding, including application
overrides; PostgreSQL's Boolean fallback applies only without a selected application cast.
Domain input conversion checks the base type; its domain CHECK runs only when the
default is selected (parse_coerce.c:232-360, clauses.c:4222-4278). SQL NULL
contexts and NULL path parameters skip the path and produce SQL NULL; RETURNING domain
constraints still run, with coercion errors reaching ON ERROR (execExpr.c:4817-4930). Context conversion
runs first: malformed JSON, invalid UTF-8/Unicode and numeric input outside PostgreSQL's
jsonb numeric range fail independently of ON ERROR, including with a NULL path.
ON ERROR handles structural path errors, result cardinality/kind errors and RETURNING
conversion/domain errors. ERROR ON EMPTY and errors evaluating or converting a behavior
value escape; budgets and cancellation always escape. RETURNING character bounds use
input conversion checks; existing domain checks also run on SQL NULL results.

The path defaults to lax. A leading `lax` or `strict` selects the mode. The path
grammar follows PostgreSQL 17.11. Paths may produce sequences, scalar items or
predicate results. A top-level unknown predicate produces the JSON null item.

| Path construct | Evaluation |
| --- | --- |
| `$`, `@`, `$name`, `$"quoted name"` | Document root, current filter item and named PASSING bindings. `@` is scoped to its innermost filter. |
| `.name`, `."quoted name"`, `.*` | One member or every member. Duplicate object keys resolve to the last value. Wildcards emit members in JSONB key order. |
| `.**`, `.**{n}`, `.**{m to n}`, `.**{m to last}` | Recursive descent in pre-order. The starting item is level 0. Finite bounds are inclusive. |
| `[i]`, `[i, j]`, `[i to j]`, `[*]`, `last` | Zero-based selection. Index expressions require one number, truncated toward zero and checked against INTEGER range. `last` denotes the last index of the enclosing subscript. Ranges are inclusive. |
| `.method()` | Converts or inspects the current item. Methods can appear in predicate operands, after filters, on variables and on parenthesized arithmetic results. |
| `?(predicate)` | Keeps each item for which the predicate is true. False and unknown discard the item. |
| `==`, `!=`, `<>`, `<`, `<=`, `>`, `>=` | Compare item pairs. A true pair suffices in lax mode. In strict mode any unknown pair makes the predicate unknown. |
| Unary `+` and `-`, binary `+`, `-`, `*`, `/`, `%` | Unary operators map over numeric items. Binary operators require one number on each side. Multiplication, division and remainder bind before addition and subtraction. |
| `exists(path)`, `(predicate) is unknown` | Test for any item, or the unknown truth value. Strict existence checks the entire sequence for errors. |
| `!`, `&&`, `||` | Three-valued negation, conjunction and disjunction. `!` takes a parenthesized predicate or `exists(...)`. `&&` binds before `||`. False short-circuits AND and true short-circuits OR. |
| `starts with "prefix"`, `starts with $name` | Case-sensitive string prefix test with a string literal or variable. |
| `like_regex "pattern" [flag "flags"]` | Boolean substring match using the admitted ARE grammar and SQL/JSON flag rules below. |

JSON strings and quoted keys use double quotes, the backslash escapes from
PostgreSQL's path scanner, including `\xHH`, `\uHHHH` and `\u{H…}`, and
Unicode scalar validation. Path keywords ignore ASCII case except `true`,
`false` and `null`. Names retain case. Decimal and exponent literals, binary,
octal and hexadecimal integers, digit separators and block comments are
accepted. SQL path constants and ordinary $name, @name and $1 SQL parameters
are resolved before rows, including skipped CASE branches and empty sources.

Lax access skips missing members, incompatible containers and out-of-bounds
indexes. A member accessor or filter can unwrap one array level per operation.
Array access treats a non-array as a singleton. Predicate and arithmetic
operands unwrap one result-array level where required. The right operand of
`starts with` retains its kind. Strict access raises structural errors and
each primitive predicate turns its data errors into unknown. Arithmetic
type, cardinality, overflow and zero-divisor errors outside a predicate
reach ON ERROR in either mode. A lax existence probe skips nonnumeric items
when testing a terminal unary sign. Strict JSON_EXISTS finishes traversal
after a match. The final result keeps array items intact.

Numbers compare exactly using JSONB decimal values. Strings compare by Unicode
code point independently of SQL collation. Booleans order false before true.
Mixed non-null kinds, objects and remaining arrays give unknown.
JSON null equals JSON null, is unequal to every non-null item, and every
ordering test between JSON null and a non-null item is false.

#### Item methods

Method names are ASCII case-insensitive. Lax mode unwraps one array level for
each method except `.type()` and `.size()`. Wrong input kinds cause a path
error in either mode after unwrapping. Primitive predicates turn suppressible
method data errors into unknown.

| Method | PostgreSQL version | Result |
| --- | --- | --- |
| `.type()` | 16 and 17 | The JSON kind name or the SQL datetime type name. |
| `.size()` | 16 and 17 | The array length. Other items give 1 in lax mode or a structural error in strict mode. |
| `.double()` | 16 and 17 | Validates a number against the finite binary64 range and keeps its JSON numeric value. A string is converted through binary64 and emitted with 15 significant decimal digits. |
| `.ceiling()`, `.floor()`, `.abs()` | 16 and 17 | Numeric input only. Ceiling and floor return an integer. Absolute value keeps display scale. |
| `.keyvalue()` | 16 and 17 | One object with `key`, `value` and `id` per member in JSONB key order. An empty object produces an empty sequence. |
| `.datetime()` | 16 and 17 | Parses an ISO datetime string into a typed date, time or timestamp, with an offset when present. |
| `.integer()`, `.bigint()` | 17 | Round numeric items to the nearest integer with ties away from zero, then check the signed 32-bit or 64-bit range. Strings use integer input syntax. |
| `.boolean()` | 17 | Preserves a Boolean. A number must have display scale zero and fit in INTEGER. Zero is false and other integers are true. Strings use the case-insensitive PostgreSQL Boolean prefixes and 1/0, with whitespace significant. |
| `.number()`, `.decimal()`, `.decimal(p[,s])` | 17 | Use exact finite JSONB decimal values. A precision and scale round with ties away from zero and check the resulting width. Precision is 1–1000 and scale is −1000–1000, defaulting to 0 when precision is supplied. |
| `.string()` | 17 | Preserves a string. Numbers keep display scale, Booleans become `"true"` or `"false"`, and datetime items use their ISO JSON spelling. |
| `.date()` | 17 | Accepts a date or takes the calendar date of an offset-free timestamp. |
| `.time([p])`, `.time_tz([p])` | 17 | Accept a time or an offset-free timestamp for `.time()`, and an explicit-offset time for `.time_tz()`. |
| `.timestamp([p])`, `.timestamp_tz([p])` | 17 | Accept a date at midnight or an offset-free timestamp for `.timestamp()`, and an explicit-offset timestamp for `.timestamp_tz()`. |

Numeric strings for `.number()` and `.decimal()` accept leading signs,
exponents, digit separators and binary, octal and hexadecimal integer input.
Integer strings accept signs, digit separators and the same alternate integer
bases. For `.double()`, decimal and hexadecimal floating-point input follows
the PostgreSQL Linux reference under invariant numeric syntax. These conversions
refuse NaN and infinity. Nonzero values that round to zero in binary64 and values
that overflow binary64 raise CS02084. Exact values admit up to 131,072 integral
digits and 16,383 fractional places. An absolute exponent above 1,073,741,823
or an expanded value beyond either numeric bound raises CS02084. The largest
magnitude is `10^131072 − 10^−16383`, subject to the statement's work and
memory grants.

The `.keyvalue()` ID is the base ordinal times 2³² plus the object's UTF-8
byte offset in that base. The context starts at ordinal zero. Mapped JSON
container variables and generated key/value objects get subsequent ordinals
when reached. Repeated references to one object share an ID within the call.
PostgreSQL computes its IDs from its own binary JSONB layout.

Datetime methods accept Gregorian dates, clocks with seconds and optional
fractional microseconds, and timestamps separated by a space or an uppercase
`T`. Offsets are numeric, or the adjacent fixed UTC spellings `Z`, `UT`,
`UTC` and `GMT`. PostgreSQL 16 uses numeric offset templates. PostgreSQL 17
uses `TZ`, which also accepts abbreviations supplied by its time-zone
configuration. Additional abbreviations are outside the supported ISO input
and raise CS02094. `.datetime("template")` is refused during binding with
CS02081. Clock and timestamp precision above six is reduced to six without
PostgreSQL's warning.

`.type()` reports `date`, `time without time zone`, `time with time zone`,
`timestamp without time zone` or `timestamp with time zone`. Offset timestamps
compare as instants. Offset times compare by their offset-adjusted clock, with
the offset breaking ties. Dates compare to offset-free timestamps at midnight.
Clocks and calendar values are incomparable. Comparisons involving a method's
datetime result and conversions between types that need a session time zone
raise CS02095. This includes taking a zoned clock from a zoned timestamp with
`.time_tz()`, which PostgreSQL allows using its session zone. Like PostgreSQL's
immutable path functions, these refusals escape predicates and ON ERROR. The
SQL/JSON functions use ISO DateStyle and UTC for SQL text output. JSON_QUERY
and JSON-targeted JSON_VALUE preserve explicit offsets in ISO JSON strings.
An otherwise valid UTC instant whose local date falls before Julian day zero
raises CS02094 on ISO JSON rendering. Cohesion routes that rendering failure
through the function's path data error handling.

#### Recursive descent

`.**` visits the starting item and all descendants. `.**{n}` visits exactly
level `n`, `.**{m to n}` visits the inclusive level range, and
`.**{m to last}` visits from level `m` through the bottom of each branch.
`.**{last}` and `.**{last to last}` visit only non-container descendants.
They omit a scalar starting item and empty containers. Level bounds are
nonnegative INTEGER literals in the path grammar or `last`. Reversed bounds
produce an empty sequence.

Traversal emits a matching parent before its children, retaining array order
and JSONB member order. In either mode the continuation skips structural
misses within a descent, such as a missing member or an incompatible
container for an accessor. Other method errors still apply. Lax unwrapping
may select an item both from a parent and from a descendant. For example,
`lax $.**.a` on `[{"a":1}]` produces two copies of 1. Each inspected item
counts toward the visit limit of the path, including items outside the requested
levels.

#### PASSING

All three functions accept ordered `expr AS name` arguments before RETURNING
or the behavior clauses. Each SQL expression is evaluated once after a
non-null context and path, even when its name is unused or repeated. Path
lookup is case-sensitive and uses the first matching argument. Unquoted SQL
aliases fold ASCII uppercase to lowercase. Quoted aliases retain their
spelling. A reached but unsupplied variable raises CS01052 in both modes
and escapes ON ERROR. Argument evaluation errors also escape ON ERROR.
Use a SQL cast to JSON or JSONB when a binding should be parsed as JSON.
PostgreSQL's per-argument FORMAT JSON clause is outside the supported
PASSING grammar.

PASSING maps SQL NULL to JSON null, Boolean and finite numeric types to their
JSON kinds, TEXT and VARCHAR to JSON strings, and JSON and JSONB to their
values. DECIMAL preserves the declared display scale and uses the available
SQL numeric value for unconstrained expressions. REAL and DOUBLE use
PostgreSQL's six and fifteen significant decimal digits. DATE, TIME,
TIMESTAMP and TIMESTAMP WITH TIME ZONE stay typed within
the path. Time-only values compare to time-only values. Dates compare to
timestamps at midnight. Offset timestamps compare as instants, using UTC for
offset-free input to a cross-type comparison. JSON output renders temporal
values as ISO strings and VALUE uses SQL temporal text. UUID, INTERVAL and
BYTEA use their PostgreSQL JSON string forms. A reached CHAR, vector, nonfinite
number or otherwise unmappable value raises CS02093. The engine has no
TIME WITH TIME ZONE type. PostgreSQL's session timezone and DateStyle have no
counterpart in the path evaluator. SQL's existing identifier limits apply.

#### Path regular expressions

PostgreSQL uses ARE for SQL/JSON and maps the XQuery flags to its regular-expression
engine. Cohesion uses the existing [ARE subset](#regular-expressions) and compiles
each pattern during path binding. Matching is case-sensitive by default.
`i` requests invariant simple case variants. `s` lets dot and negated
classes match LF. `m` makes LF a line boundary and composes with `s`.
`q` makes the entire pattern literal and ignores `s`, `m` and `x`.
Repeated flags are accepted. `x` without `q` raises CS02089 because XQuery
whitespace rules differ from expanded ARE syntax. Unsupported flag letters
also raise CS02089.

The ARE operators and escapes in the section above also apply to paths.
They include POSIX classes, ARE directors and leading options, word and
absolute anchors, lazy quantifiers, and ARE meanings for escapes such as
`\b` and `\B`. XQuery's XML name classes, Unicode property escapes and class
subtraction raise CS02085. Backreferences, lookaround, unsupported group
extensions, BRE/ERE modes, collating elements, equivalence classes and
numeric regex escapes raise the same code. Character classes and case
mappings use the runtime's invariant Unicode data, characterized against
C.UTF-8 PostgreSQL. XQuery class membership and PostgreSQL locale-specific
answers can differ. Anchors and dot use PostgreSQL's LF rules. Matching is
existential and exposes neither match positions nor subexpression selection.
CS02086 reports the existing pattern length, depth, repetition, class and
automaton limits.

One evaluation of a path takes at most 1,000,000 visits. Each predicate, pair,
inspected item and regex work estimate counts. The count starts again with each
call of a function, each row and each path of JSON_TABLE, so a long table never
reaches the limit with paths that are cheap for one row. The timeout of the
statement and its cancellation token end a statement that takes too long.
Transient sequences, PASSING values and encoded regex subjects use
StatementMemoryBudget. CS05094 reports those limits and the 65,536 UTF-16-unit
path and 256-level path grammar limits. The regex compiler shares the statement
memory grant (CS05067). Budgets and cancellation always escape ON ERROR.
Narrow paths continue to read the admitted DOM and normalize only selected
results. Persisted definitions use canonical SQL text and the existing
volatility and placement rules.

CS01068 reports a nonconstant path and CS01069 an invalid SQL/JSON function
signature. CS02081 reports malformed paths or datetime templates. CS02082
reports structural and subscript range errors, CS02083 reports ERROR ON EMPTY,
and CS02084 reports numeric, typmod or descent level range errors. CS02094
reports invalid datetime input, type or precision, and CS02095 reports an
operation requiring a session time zone. CS05093 reports scalar-kind,
cardinality or item method conversion errors. A path division or remainder
by zero outside a predicate reports CS02001.

The reference is PostgreSQL 17.11's
[grammar](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/utils/adt/jsonpath_gram.y),
[scanner](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/utils/adt/jsonpath_scan.l),
[path executor](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/utils/adt/jsonpath_exec.c)
and [SQL expression evaluator](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/executor/execExprInterp.c).
### JSON constructors and aggregates

The constructor and aggregate semantics use PostgreSQL 16.15 as their reference.
The SQL/JSON names are contextual. The constructors and their aggregates use
these forms.

| Form | Default NULL behavior and result |
| --- | --- |
| `TO_JSON(value)`, `TO_JSONB(value)` | A typed SQL NULL returns SQL NULL. Other inputs become a JSON or JSONB value respectively. |
| `ARRAY_TO_JSON(array)` | A typed SQL NULL returns SQL NULL. A present SQL array becomes a JSON array. |
| `JSONB_BUILD_OBJECT(key, value [, key, value …])` | SQL NULL values become JSON null. The argument count must be even, including zero. |
| `JSONB_BUILD_ARRAY([value [, …]])` | SQL NULL values become JSON null. |
| `JSON_OBJECT(key VALUE value [, …] [null clause] [unique clause] [RETURNING type])` | `NULL ON NULL`. A colon can replace `VALUE`. |
| `JSON_ARRAY(value [, …] [null clause] [RETURNING type])` | `ABSENT ON NULL`. |
| `JSON_ARRAY(query [RETURNING type])` | Aggregates the query's single output column in input order, omitting SQL NULL. No input rows yield SQL NULL. |
| `JSON_OBJECTAGG(key VALUE value [null clause] [unique clause] [RETURNING type])` | `NULL ON NULL`. A colon can replace `VALUE`. |
| `JSON_ARRAYAGG(value [ORDER BY keys] [null clause] [RETURNING type])` | `ABSENT ON NULL`. |
| `JSONB_AGG([DISTINCT \| ALL] value [ORDER BY keys])` | SQL NULL values become JSON null. |
| `JSONB_OBJECT_AGG([DISTINCT \| ALL] key, value [ORDER BY keys])` | SQL NULL values become JSON null. |

The null clause is `NULL ON NULL` or `ABSENT ON NULL`. The uniqueness clause is
`WITH UNIQUE [KEYS]` or `WITHOUT UNIQUE [KEYS]`. The default is `WITHOUT UNIQUE KEYS`.
The `VALUE` and colon forms both accept compound key expressions. PostgreSQL
requires parentheses for compound keys with `VALUE`. The ordinary JSONB
builder calls use Cohesion's usual call limits. PostgreSQL limits ordinary
function calls to 100 arguments. For an empty scalar object or array, only
`RETURNING` is applicable. An empty list
returns `{}` or `[]`. Every aggregate returns SQL NULL on zero input rows after FILTER.
An absent-on-null aggregate with input rows but no retained members returns an
empty object or array. A typed JSON argument containing JSON null remains a JSON
value. PostgreSQL's JSONB object builder also omits a JSON null member under
`ABSENT ON NULL`, including an embedded JSON or JSONB null. JSON arrays retain that
embedded JSON null.

A SQL array value becomes a JSON array in element order. The element type
determines scalar conversion, and NULL elements become JSON null even under
`ABSENT ON NULL`. An empty SQL array becomes `[]`. A SQL NULL array follows the
constructor's NULL policy in the table.

A SQL NULL key fails with CS02097. The JSON-text scalar object constructor skips
an absent pair's key if uniqueness is disabled. An array, JSON or JSONB key fails with
CS02097 when evaluated for inclusion or uniqueness. Other keys use the same text
spelling as the corresponding scalar value, without the value's enclosing JSON
quotes. Key equality uses the entire coerced spelling and is independent of
SQL collation. A duplicate fails with CS02098 when uniqueness is enabled,
including a key whose value is omitted. The uniqueness clause checks the
constructed object's own keys. JSON and its textual returns preserve repeated
keys and input order. JSONB keeps the last retained value for a repeated key and
applies the [canonical JSONB spelling](#jsonb-spelling-and-structural-comparisons).

An explicit `RETURNING` accepts built-in JSON, JSONB, TEXT, VARCHAR (CHARACTER
VARYING), CHAR (CHARACTER), and unbounded BYTEA, including the dialect's
aliases and supported character length modifiers. SQL/JSON defaults to JSONB when a
declared argument type is JSONB, and to JSON otherwise. BYTEA holds the UTF-8
JSON text. VARCHAR and CHAR length modifiers use explicit cast truncation.
Fixed CHAR also pads the result. Other RETURNING types, including domains,
report CS01069. The `FORMAT JSON` clause on inputs, query inputs or output,
including its optional encoding, reports CS01096. Use an explicit JSON or JSONB
cast to embed text as parsed JSON. A typed JSONB literal also embeds its value.
The dialect requires a cast for a JSON text literal. PostgreSQL can coerce
completed objects and arrays to other types when a corresponding explicit cast exists.

All of the aggregates accept `FILTER (WHERE predicate)`, grouping and the same
window frames as built-in aggregates. PostgreSQL's SQL/JSON aggregate grammar
allows inner `ORDER BY` on JSON_ARRAYAGG and does not accept `DISTINCT` or `ALL`.
The ordinary JSONB aggregate calls accept both quantifiers and inner ordering.
Their DISTINCT keys must be aggregate arguments. SQL JSON has no ordering in
these aggregate modifiers. With inner ordering, ASC defaults to NULLS LAST and
DESC to NULLS FIRST. Ordinary query, subquery and window ordering still use the
dialect's usual NULL placement. Windowed JSON aggregation accepts FILTER and
the window clause's order. DISTINCT and aggregate ORDER BY inside a windowed
JSON call report CS05032. Without ordering, accumulation follows the engine's
input order, which can vary with the plan.

| SQL input | JSON value and object key spelling |
| --- | --- |
| TINYINT, SMALLINT, INTEGER, BIGINT, NUMERIC | Exact decimal digits. NUMERIC preserves its declared scale or the available unconstrained display scale. |
| REAL, DOUBLE PRECISION | Shortest round-trip decimal digits with PostgreSQL's notation thresholds. NaN, Infinity and -Infinity are JSON strings. |
| BOOLEAN | `true` or `false`. |
| TEXT, VARCHAR, CHAR | JSON strings. CHAR retains its padding. |
| DATE, TIME, TIMESTAMP, TIMESTAMPTZ | ISO strings. Timestamps use `T`. TIMESTAMPTZ renders in UTC with `+00:00`. |
| INTERVAL | A PostgreSQL-style day and clock string from the engine's TimeSpan. |
| BYTEA, UUID | A lowercase hexadecimal bytea string with the `\x` prefix, or a lowercase hyphenated UUID. |
| JSON, JSONB | Embedded JSON values. JSON text preserves its input spelling when the output is text JSON. |

Finite float digits come from the .NET round-trip formatter. At a representable
rounding boundary PostgreSQL can keep an extra digit. For example, the REAL
input `939933568` renders as `9.399336e+08` in Cohesion JSON and
`9.3993357e+08` in PostgreSQL JSON. Both spellings round to the same REAL.
Cohesion uses fixed ISO dates, UTC timestamps and hex BYTEA, independent of PostgreSQL's
DateStyle, TimeZone, extra_float_digits and bytea_output settings. TIME,
TIMESTAMP, TIMESTAMPTZ and INTERVAL can show a seventh fractional digit because
Cohesion stores 100 ns ticks. The date range is year 0001 through 9999, with
finite dates and timestamps only. The INTERVAL type stores one duration. For example,
`24:00:00` and `1 day` both format as `1 day`. PostgreSQL preserves a separate
clock field, calendar months and years, and can change its text with IntervalStyle. SQL NUMERIC arguments use the engine's finite Decimal domain. Its 96-bit
coefficient and 28-place scale can retain fewer trailing zeros than PostgreSQL's
unconstrained numeric. PostgreSQL has SMALLINT as its smallest signed integer type. Cohesion's TINYINT
uses the same JSON representation. TIME WITH TIME ZONE and vector values
are outside the constructor surface. Existing Cohesion JSON depth, Unicode
and JSONB numeric admission rules apply. The legacy text routines
`json_build_object`, `json_build_array`, `json_agg`, and `json_object_agg` are
outside this constructor surface.

`ARRAY_TO_JSON(a)` and `TO_JSON(a)` produce the same compact JSON for a SQL
array. `TO_JSONB(a)` uses JSONB formatting. This dialect has no row pretty
printer. PostgreSQL's optional second Boolean argument to `ARRAY_TO_JSON`
fails with CS01006 here, as does passing a non-array. Direct CAST between a
SQL array and JSON or JSONB in either direction fails with CS02011. For output
use a conversion function. For input use `ARRAY(query)` over scalar rows.
Neither `jsonb_array_elements` nor `jsonb_array_elements_text` is available.

Untyped string and NULL literals in the polymorphic `TO_JSON`, `TO_JSONB`,
`ARRAY_TO_JSON` and `JSONB_AGG` calls need a cast (CS01006). The engine uses supplied parameter types, with a
bound NULL available as SQL NULL. JSONB_BUILD_OBJECT uses CS01006 for an odd
count. Built-in scalar constructors are immutable with the fixed formatting rules
above. PostgreSQL catalogs TO_JSON, TO_JSONB, ARRAY_TO_JSON, JSONB_BUILD_OBJECT and JSONB_BUILD_ARRAY
as stable. Cohesion admits its scalar constructors in
stored and virtual generated expressions, DEFAULT, CHECK, partial-index
predicates, SQL functions and views. The SQL/JSON query constructor accepts SELECT and bare VALUES. A SELECT over
a VALUES relation supports query ordering and limiting. The constructor follows
the engine's subquery placement and query-body rules, including restrictions on
WITH within subqueries.
It renders as a scalar SELECT of JSON_ARRAYAGG over a derived query, with a
single-column alias list enforcing the output width (CS05013). Scalar constructor
arguments evaluate at execution, including parameters. Aggregates in views use
the same state and memory grant as ad hoc queries. CS05067 refuses growth when
the statement grant is exhausted, and cancellation can interrupt accumulation
and normalization.

Reference sources at PostgreSQL `REL_16_15` include
[grammar](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/parser/gram.y),
[parse analysis](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/parser/parse_expr.c),
[JSON](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/utils/adt/json.c),
[JSONB](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/utils/adt/jsonb.c),
and [JSON support](https://github.com/postgres/postgres/blob/REL_16_15/src/backend/utils/adt/jsonfuncs.c).

### JSON_TABLE

A JSON_TABLE in FROM expands a document into typed rows. Each path is a
string literal. SQL parameters can supply the document, PASSING values and
DEFAULT expressions. The document accepts the same character, JSON, JSONB
and SQL NULL inputs as the [path functions](#sqljson-path-functions-1722-1798).

~~~sql
[LATERAL] JSON_TABLE(
  context [FORMAT JSON], 'row path' [AS path_name]
  [PASSING expression AS name [, ...]]
  COLUMNS (column [, ...])
  [{EMPTY [ARRAY] | ERROR} ON ERROR]
) [[AS] alias [(column_alias [, ...])]]

column =
    name FOR ORDINALITY
  | name type [FORMAT JSON] [PATH 'path'] [wrapper] [quotes]
      [behavior ON EMPTY] [behavior ON ERROR]
  | name type EXISTS [PATH 'path'] [{TRUE | FALSE | UNKNOWN | ERROR} ON ERROR]
  | NESTED [PATH] 'path' [AS path_name] COLUMNS (column [, ...])

wrapper = WITHOUT [ARRAY] WRAPPER
        | WITH [CONDITIONAL | UNCONDITIONAL] [ARRAY] WRAPPER
quotes  = {KEEP | OMIT} QUOTES [ON SCALAR STRING]
~~~

For example, this query keeps orders even when no item meets the threshold.
The position counts matching items within each document.

~~~sql
SELECT d.id, jt.position, jt.sku, jt.qty
FROM orders d
LEFT JOIN JSON_TABLE(d.doc, '$.items[*]?(@.qty >= $min)'
    PASSING d.minimum AS min
    COLUMNS (position FOR ORDINALITY, sku TEXT, qty INT)) AS jt ON TRUE
ORDER BY d.id, jt.position;
~~~

- The context and PASSING expressions see preceding FROM items with or
  without LATERAL. A dependency starts a new scan for each left row.
  Forward references give `CS01015`. Correlation across RIGHT or FULL
  gives `CS01072`. PASSING bindings are visible to every path.
- Each row path item starts a row. SQL NULL and an empty root sequence
  give no rows. JSON null is an item. Paths default to lax. Table-level
  `EMPTY ON ERROR` (also `EMPTY ARRAY ON ERROR`) discards the **whole**
  failed row sequence, even after earlier matches. `ERROR ON ERROR`
  propagates row path errors at every depth. Both settings leave column
  behavior unchanged. Invalid path syntax, document conversion, SQL input
  evaluation, missing variables, budgets and cancellation escape either policy.
- One FOR ORDINALITY column per path gives an INTEGER starting at one.
  Each child starts again for each parent. A parent repeats for its child
  rows. Sibling paths append their rows in declaration order with SQL NULL
  in the other siblings' columns, including their ordinalities. If the
  whole sibling group is empty the parent survives once with NULL children.
  This applies recursively within the expression nesting limit. At each
  level direct columns precede all nested groups in the output.
- Path and column names share one namespace across the entire source
  (`CS01097` for duplicates). An unnamed root reserves `json_table_path_0`.
  An omitted column PATH selects a single member of the current row item
  named by the declared column. Thus `Price` selects `$."price"` and
  `"A.b"` selects `$."A.b"`. Output aliases have no effect on selection.
  Use FOR ORDINALITY inside COLUMNS. A second typed list after the alias
  gives `CS01093`. PLAN and PLAN DEFAULT give `CK00001`.

| Column | Evaluation and defaults |
| --- | --- |
| Ordinary typed column | JSON_VALUE with the declared RETURNING type. Both clauses default to NULL and allow NULL, ERROR or DEFAULT expression. |
| FORMAT JSON, JSON or JSONB type, or explicit wrapper or quotes | JSON_QUERY. Both clauses default to NULL and additionally allow EMPTY [ARRAY] and EMPTY OBJECT. The defaults are WITHOUT WRAPPER and KEEP QUOTES. WITH alone means unconditional. CONDITIONAL wraps multiple items. An empty sequence still uses ON EMPTY. OMIT QUOTES requires WITHOUT WRAPPER. |
| EXISTS | JSON_EXISTS with FALSE ON ERROR and no ON EMPTY. UNKNOWN gives SQL NULL. INTEGER uses 1 and 0. Other types use Boolean result conversion. |

Types use the same names, aliases, modifiers, registered domains and input
checks as JSON_VALUE RETURNING. The built-in families are BOOLEAN,
TINYINT, SMALLINT, INTEGER, BIGINT, REAL, FLOAT / DOUBLE PRECISION,
DECIMAL / NUMERIC, CHAR, VARCHAR, TEXT, BINARY, VARBINARY, BYTEA / BLOB,
DATE, TIME, TIMESTAMP, TIMESTAMPTZ, INTERVAL, UUID, JSON and JSONB.
Existing one-dimensional array types follow the same RETURNING conversion
rules. No PostgreSQL record or JSON-to-SQL array population is added.
Domains over JSON and JSONB use query semantics. DEFAULT restrictions,
conversion failures and all path and scalar differences described above
apply equally to these columns.

The reference is PostgreSQL 17.11's [grammar](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/parser/gram.y#L14138-L14283),
[column transformation](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/parser/parse_jsontable.c#L251-L446),
[executor](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/utils/adt/jsonpath_exec.c#L4241-L4480)
and [SQL rendering](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/utils/adt/ruleutils.c#L11779-L11943).
The engine uses contextual syntax, its existing SQL identifier and type
rules and its PASSING expression syntax without per-value FORMAT or ENCODING.
It evaluates PASSING before the document for row selectors and again
for each active typed column. If the inputs include a SQL subquery, the
engine reuses the prepared argument values for columns. In this case
PostgreSQL can evaluate volatile arguments more often. The forward cursor can stop at
LIMIT before evaluating later columns or sibling paths. PostgreSQL's
TableFuncScan fills a tuplestore first. Each requested row path still
finishes before its first row. The statement memory limit above covers
retained sequences, nested expansion and output evaluation. The visit limit
above holds for each row path and for each typed column by itself.
Views and SQL functions store the same canonical query text as for other
table functions.

## Integer bitwise operators (#1721, SQ-O2)

`&` is AND, `|` is OR, `#` is XOR, prefix `~` is NOT, and `<<` / `>>`
are left and arithmetic right shifts. AND, OR and XOR promote SMALLINT, INTEGER and
BIGINT operands to the wider width. Shifts take an INTEGER count (a SMALLINT count
widens) and return the left operand's type. A BIGINT count has no matching operator
and fails during binding with CS02077 (42804), including a typed NULL count.
Every noninteger operand (including TINYINT, NUMERIC, floating, text, Boolean, binary
and temporal values) fails with the same code. Validation includes every possible
CASE/COALESCE result and nested parameter value before rows execute, including empty
inputs and unselected alternatives. An untyped NULL operand propagates NULL; two
untyped NULLs use INTEGER result metadata. Domains use their base integer widths.
Bound SQL types determine evaluation widths even when a selected CASE/COALESCE value
has a different CLR integer width.

All five binary operators share PostgreSQL's generic-operator precedence with concatenation:
above predicates/comparisons and below addition/subtraction, associating left.
`1 | 2 & 3` means `(1 | 2) & 3`, yielding INTEGER 3. Prefix `~` takes that
same precedence: `~1 + 2` means `~(1 + 2)`. Unary signs and `::` still bind
more tightly. Parentheses preserve a right-nested generic expression. Adjacent angle
brackets form shifts; spaces/comments between the brackets are syntax errors.

SMALLINT shifts compute in 32 bits and then truncate to 16 bits. Their counts and
INTEGER operand counts are effectively modulo 32; BIGINT operand counts are modulo
64, including negative counts. Right shifts extend the sign bit and left-shift overflow
wraps in two's complement. Thus `32767::SMALLINT << 1` is SMALLINT -2,
`1::SMALLINT << 16::SMALLINT` is SMALLINT 0,
`(-32768)::SMALLINT >> 16::SMALLINT` is SMALLINT -1, and `1 << 32` is INTEGER 1.
These follow PostgreSQL's INTEGER-count signatures and native integer shifts.

Canonical text preserves these operators in views, column defaults and CHECK constraints
across reopen. The old renderer branches and all existing identifier rules retain their
canonical forms; no SQL, compiled-schema or wire version changes. SQL handles `#` and
shift pairs locally, leaving shared tokens and OQL/GQL behavior unchanged. All three
profile corpora pin `#`, `~`, `&`, `|`, `<<`, `>>`; GQL additionally
pins label operators and graph arrows. InMemory and TCP preserve typed values and CS02077.

PostgreSQL references (local clone): `src/backend/parser/gram.y:904-914,15368-15371`;
`src/include/catalog/pg_operator.dat:2274-2328`, `pg_cast.dat:23-24,33-36`;
`src/backend/utils/adt/int.c:1401-1527`, `int8.c:1215-1271`.

## Literals

Names may be delimited with double quotes, including reserved words, spaces and
literal dots. The parser removes delimiters from identifier values for catalog
binding while retaining their identifier token classification. Schema/table
qualification uses a dot **outside** the delimiters: `"dbo"."order details"` is
qualified, while `"order.details"` names one table. This applies to DML target
columns, expression references, aliases and DDL table/index/constraint names.
Embedded double quotes are doubled: `"a""x"` names one identifier, `a"x`.
Before #1235, the base lexer read that adjacent spelling as column `a` followed by alias `x`.
Persisted base view text containing it can rebind differently or fail on reopen; no stored-text
migration is provided. Recreate an affected view with `"a" "x"` or `"a" AS "x"` to retain the
column/alias interpretation. Whitespace between delimited identifiers remains significant.

| Form | Examples | AST literal type |
|---|---|---|
| National string | `N'héllo'` (adjacent prefix; canonical output `'héllo'`) | `String` |
| String | `'it''s'` (doubled-quote escape) | `String` |
| Integer | `42` | `Integer` |
| Float | `3.14`, `.5`, `1e10` | `Float` |
| Date | `DATE '2024-01-01'`; exactly yyyy-MM-dd | `Date` (DateOnly) |
| Time | `TIME [WITHOUT TIME ZONE] '10:30[:ss[.fffffff]]'`; canonical `TIME '10:30:00'` | `Time` (TimeOnly) |
| Timestamp | `TIMESTAMP [WITHOUT TIME ZONE] '2024-01-01[ T10:30[:ss[.fffffff]]]'`; one space or T separates date and time; canonical `TIMESTAMP '2024-01-01 10:30:00'` | `Timestamp` (DateTime) |
| Timestamp with zone | `TIMESTAMPTZ '2024-01-01 10:30:00[Z or +/-HH:mm]'`, or `TIMESTAMP WITH TIME ZONE`; canonical seven fractional digits and explicit offset | `TimestampWithTimeZone` (DateTimeOffset) |
| Day-time interval | `INTERVAL '3' DAY`, `INTERVAL '1:30' HOUR TO MINUTE`, `INTERVAL '2 days 3 hours'`, `INTERVAL 'P1DT2H'`; canonical `INTERVAL 'PT93600S'` for the last example | `Interval` (TimeSpan) |
| Binary string | `X''`, `X'00ff'`, `x'ABCD'`; adjacent prefix, even-count hexadecimal digits; canonical `X'00FF'` | `Binary` (byte[]) |
| Boolean | `TRUE`, `FALSE` | `Boolean` |
| Null | `NULL` | `Null` |

Typed literals execute in every scalar position, including predicates, IN, CASE, VALUES,
UPDATE and literal DEFAULTs. The parser validates their text and stores canonical values;
invalid contents report CS00008 over the complete literal. A bare date, time or interval
remains a column reference. X and N prefixes must touch the quote: `X '00'` is not a literal.
X is the ISO binary string form; PostgreSQL instead treats X as a bit-string form.

Times use 00..23 hours, 00..59 minutes and seconds, and at most seven fractional digits.
TIME accepts single-digit hours (1:02), AM/PM (1 PM, 12:02 am), and a trailing
fractional dot (13:45:00.). A written zone is validated and discarded, as PostgreSQL time_in
does (date.c:1475-1510). Numeric zones accept +/-HH, +/-HHMM, +/-HHMMSS and colon-separated
hours/minutes/seconds, within +/-15:59:59. The fixed abbreviation vocabulary is Z, UT, UTC, GMT,
EST/EDT, CST/CDT, MST/MDT, PST/PDT, CET/CEST, EET/EEST and JST (case-insensitive). Other
abbreviations and named regional zones remain unsupported: no server timezone database or
date-dependent zone resolution is provided. TIMESTAMP literals reject zones. TIMESTAMPTZ accepts Z or an offset within
+/-14:00; missing offsets mean UTC. Regional named zones, BC years, infinity, epoch, today and now
are outside the grammar. `SqlLiteralText` exposes the invariant text readers publicly in
Sql.Language, for reuse by CAST. Plain-string TIME and INTERVAL assignment use the same readers
as CAST (#1422), including surrounding ASCII whitespace trimming; non-ASCII whitespace is rejected.
24:00 remains rejected because TimeOnly cannot represent the following midnight. More than
seven fractional digits remain rejected because storage preserves exact 100 ns ticks; PostgreSQL
rounds to microseconds instead. DATE and timestamp assignment retain
their input grammar through SqlTemporalText, including TIMESTAMP ignoring a written offset.

INTERVAL is day-time only. An unqualified bare signed number means seconds, as in PostgreSQL:
INTERVAL '12' and CAST('12' AS INTERVAL) both yield twelve seconds. Qualifiers DAY, HOUR, MINUTE and SECOND and descending TO
ranges are consumed greedily; multi-field values use a space after DAY and colons between
clock fields. Subordinate hours are below 24, and subordinate minutes/seconds below 60.
Only SECOND admits a fraction in qualified forms. A leading sign applies to the whole
qualified value. Unit strings accept signed decimal weeks, days, hours, minutes, seconds, milliseconds
and microseconds (including w/d/h/m/s, hr/hrs, min/mins, sec/secs, ms/msec and us/usec aliases),
once per field, following PostgreSQL datetime.c:188-250. An implicit day before an hour
unit is accepted: 1 2 hours is 1 day 02:00 (datetime.c:3748). Optional @ and final ago
are accepted; ago negates the whole interval (datetime.c:3807-3818). ISO durations use P with D and
T with H/M/S in descending order, or a standalone PnW week duration, with an optional leading sign. All durations must fit
TimeSpan exactly at 100 ns resolution; fractions have at most seven digits. Canonical
text is optional minus, PT, total seconds and S. Year/month fields in every spelling
(including YEAR TO MONTH, year/yr/mon/mons, quarter/decade/century/millennium units, 1-2,
P1Y2M, P0001-02-03T04:05:06 and the basic P00010203T040506) report CK00001;
PT1M is one minute. Field precision, temporal precision,
numeric/UUID/JSON/BYTEA typed strings and B/E/U& string prefixes also report CK00001.
TIME WITH TIME ZONE is recognized but refused: CS00005 in declarations and CAST
(see [Type names](#type-names-the-sqltypenames-table)), CK00001 as a typed literal.
INTERVAL arithmetic and unary minus on INTERVAL execute under the #1120 contract below.

Unqualified PostgreSQL clock forms accept `1 day 02:03:04`, `1 02:03:04` and
`02:03:04`, including fractional seconds. Days and clocks have independent signs:
`-1 day -02:03:04` is -93784 seconds; `-1 02:03:04` is -79016 seconds
(datetime.c:3504-3596). `hh:mm` means hours/minutes; a fraction in a two-field clock
makes it minutes/seconds (`2:03.5` is 123.5 seconds). Clock hours may exceed 23;
minutes are 0..59 and seconds 0..60, following DecodeTimeCommon
(datetime.c:2656-2740). The complete duration must fit TimeSpan, including both endpoints;
overflow is CS00008. Empty minute/second fields mean zero and a seconds fraction may omit its integer or
fractional digits (`02::04`, `02:03:.5`, `02:03:04.`), as those PostgreSQL readers allow.
The pure day-time ISO form `P1DT2H` is supported, as PostgreSQL's
DecodeISO8601Interval supports day and time designators (datetime.c:3990-4026, 4126-4138).

In-process binary row values are result-owned snapshots. Changing a returned byte array
(including the backing array of GetBytes) cannot change another output cell, later row,
function call, default-driven INSERT or stored/indexed value. Binary parameters are
snapshotted into completed results before execution returns.
Shared constants, function results, parameters, defaults and retained execution slots copy
when supplying a row value. Fresh stored payloads transfer directly; repeated uses detach
at their source. Result materialization adds no blanket binary copy.

The engine infers and evaluates an integer literal as INTEGER when it fits, otherwise BIGINT,
and a fractional or exponent
literal as an exact `System.Decimal`, whatever the target. A literal its type cannot
hold reports `CS02002` and names itself, for example
`integer literal 9223372036854775808 exceeds BIGINT.`: an integer literal above
9223372036854775807 (write `12345678901234567890.0` for a larger exact value), or
a fractional literal Decimal cannot hold exactly, with more than 28 decimal places
or beyond Decimal's range (`1e-30`, `1e40`), even when it is stored into a REAL or
DOUBLE column. Bind such approximate values as parameters. A negated integer
literal is read as one signed literal, so `-9223372036854775808` is the BIGINT
minimum. Inside `CAST` an unrepresentable literal stays a CAST failure.

## Enumerated types

```sql
CREATE TYPE mood AS ENUM ('quiet', 'busy', 'asleep');
CREATE TYPE empty_mood AS ENUM ();
CREATE TABLE readings (id INT PRIMARY KEY, state mood DEFAULT 'quiet');
INSERT INTO readings VALUES (1, 'busy');
ALTER TYPE mood ADD VALUE IF NOT EXISTS 'awake' BEFORE 'busy';
ALTER TYPE mood ADD VALUE 'tired' AFTER 'busy';
ALTER TYPE mood RENAME VALUE 'busy' TO 'active';
SELECT state::text FROM readings WHERE state < 'asleep' ORDER BY state;
SELECT enum_first(NULL::mood), enum_last(NULL::mood);
DROP TABLE readings;
DROP TYPE IF EXISTS mood, empty_mood RESTRICT;
```

`CREATE TYPE name AS ENUM ( [ 'label' [, ...] ] )` takes string literals.
Double an embedded single quote. A label can be empty or contain whitespace.
Labels are case-sensitive regardless of the database collation. The maximum
is 63 UTF-8 bytes, with no zero byte (CS02110). Repeating a label is CS03050.
These rules follow PostgreSQL REL_16_6, `commands/typecmds.c` (DefineEnum),
`catalog/pg_enum.c` (EnumValuesCreate) and `utils/adt/enum.c` (enum_in).

Order comes from the declaration. In the example, `quiet < busy`.
Comparisons, grouping, DISTINCT, set operations, MIN/MAX, and index scans
use that order. An ordinary string literal or a text parameter takes the
enum type in an assignment or comparison. Use `CAST(text_expression AS mood)`
for typed text and `state::text` for the label. Unknown labels, including
wrong case, raise CS02022 (22P02). Comparisons with a different enum type,
numeric operand or typed text raise CS02055, and so does a foreign key between
columns of two enum types or of an enum and text (42804). A common type cannot combine
an enum with a number (CS02080). CASE branches, COALESCE, GREATEST,
LEAST, VALUES and set operations can combine one enum type with untyped
labels and NULL. GREATEST and LEAST ignore NULL arguments and return NULL
if all arguments are NULL. Their results retain the enum type, as do NULLIF
and the aggregate and window forms of MIN and MAX. Typed text requires an
explicit cast. IN and IS DISTINCT FROM use enum equality. In a subquery,
a bare string or NULL projected by SELECT has already resolved to text.
Concatenation emits the label.
Result metadata uses String and rows expose strings in process and on the
wire. Both forms of COPY TO export label text.

`ALTER TYPE name ADD VALUE [IF NOT EXISTS] 'label' [BEFORE 'neighbor' | AFTER 'neighbor']`
inserts immediately before or after an existing label. Omitting the position
appends the label, including on an empty enum. The label rules above apply.
`IF NOT EXISTS` skips a duplicate without checking the neighbor or changing
the order. It issues no notice.

`ALTER TYPE name RENAME VALUE 'old' TO 'new'` changes the spelling returned
for existing rows. It preserves equality, order and indexes. The new name
must be unused, even when it matches the old name (CS03050). A missing
neighbor or old label raises CS02112 (22023). A missing type raises CS01052,
and a domain or built-in type raises CS01110 (42809). After a rename the old
spelling raises CS02022 in conversions. The reference is PostgreSQL REL_16_6
`commands/typecmds.c` (AlterEnum) and `catalog/pg_enum.c` (AddEnumLabel and
RenameEnumLabel).

`enum_first(value)` and `enum_last(value)` return the first and last values
of the argument's enum type, including for a typed NULL. An empty enum
raises CS02113 (55000). Passing a domain over an enum or any other
non-enum argument raises CS01006.
See PostgreSQL REL_16_6 `utils/adt/enum.c` (enum_first and enum_last).

`DROP TYPE [IF EXISTS] name [, ...] [RESTRICT]` checks the entire list
before removing any type. A reference from a column, domain, function,
view or stored expression prevents removal (CS03302). Startup scripts own
their declarations and session DDL cannot alter or drop them (CS03066).
`COHESION_SCHEMA.ENUM_LABELS` gives one-based positions. In
`COHESION_SCHEMA.TYPES`, BASE_TYPE is ENUM, IS_DOMAIN is NO and IS_SQL_DEFINED
is YES. INFORMATION_SCHEMA.COLUMNS reports USER-DEFINED. This view has no UDT
name or schema columns.

### Enum arguments and results

At a text input the binder converts the complete enum expression to its label.
This includes domains over enums, conditional expressions, scalar subqueries
and function results. SQL NULL stays NULL. A text domain checks the converted
label. An expression that unexpectedly returns an internal enum value for a
declared text result raises CS02055 and names the expression.

| Family | Cohesion | PostgreSQL 16 |
|---|---|---|
| Comparisons, `BETWEEN`, grouping, ordering, `MIN`, `MAX`, value windows and common-type forms | Preserve the enum and declaration order. Incompatible comparisons raise CS02055. | Same for matching enums and untyped labels. |
| `COLLATE` | CS02055 on an enum. Cast to text first to collate labels. | Refuses the enum (42804). |
| Scalar and set-returning functions, including regex and array text arguments, SQL-defined text parameters and domains over text | Use the label before parameter checks. An enum parameter keeps its named type. | A text parameter generally needs `::text` (42883). Explicit casts to text domains work. |
| Text input to `to_tsvector`, `to_tsquery`, `plainto_tsquery`, `phraseto_tsquery`, `websearch_to_tsquery` and `text @@ query` | Analyze the label with the selected configuration. The match operator uses the default configuration. SQL NULL stays NULL. | Requires `::text` (42883). |
| Search configuration name | Requires a constant. Even a cast enum literal raises CS05102. | An enum cannot supply a `regconfig` argument (42883). |
| Vector and query inputs to `@@`, query inputs to `&&`, `\|\|`, `<->` and `!!`, and all inputs to `ts_rank` and `ts_rank_cd` | An enum in these positions raises CS01006. | Refuses the enum (42883). |
| `CREATE INDEX ... USING FULLTEXT` on an enum column | Rejects the key at index creation (CS05103). | No FULLTEXT access method (42704). |
| `STRING_AGG` and `LISTAGG`, including DISTINCT, ordered, filtered and window calls | Use labels for both value and delimiter. DISTINCT compares enum labels exactly. An enum sort key keeps declaration order. `LISTAGG` requires `WITHIN GROUP`. | `STRING_AGG` needs `::text` for either argument (42883). No `LISTAGG`. |
| Text concatenation (`\|\|`), `CONCAT` and `CONCAT_WS` | Use labels, including the separator. A JSONB operand in text concatenation uses its canonical spelling. | Accepts `enum \|\| text` and variadic enum values. Refuses two enums, JSONB with enum, or an enum separator (42883). |
| `LIKE`, `ILIKE`, `SIMILAR TO` and regex operators | Use labels for input, pattern and escape where applicable. Usual pattern and escape rules apply. | Requires a text cast (42883). |
| `IS JSON` and SQL/JSON functions including `JSON_TABLE` | Test or parse the label as document text. Text variables and defaults use labels. Path syntax still requires a literal or a supported parameter. | `IS JSON` requires a text cast (42804). Version 16 lacks these SQL/JSON query functions and `JSON_TABLE`. |
| JSON and JSONB constructors and aggregates | Serialize enum values as JSON strings and use labels as object keys. NULL keys raise CS02097. | Also uses labels and refuses NULL keys. |
| JSON and JSONB `->`, `->>` and JSONB `?` | Use the label as a key, even for numeric labels. An enum cannot supply the JSON or JSONB document. | Requires a text cast for an enum key (42883). |
| JSONB `?\|`, `?&`, `@>` and `<@` | A single enum cannot supply a key collection or JSONB operand (CS02055). | Also refuses a scalar enum (42883). |
| PostgreSQL JSON paths and deletion (`#>`, `#>>`, `-`, `#-`) | No such JSON overloads. The path spellings raise CS00003. Subtraction with an enum raises CS02055. `#-` parses as bitwise XOR and negation (CS02003 for an enum). | Supports these operations with the appropriate types, refuses a scalar enum (42883). |
| Array elements, searches and replacements | Refuse enum elements at binding (CS02096). Cast the elements to text to build a text array. | Supports arrays of enums. |
| Sequence name arguments and `::regclass` | Look up the label as a sequence name. | Requires explicit conversion of an enum through text. |

### Limits and differences from PostgreSQL

- Type names follow the same flat, case-insensitive namespace and reserved
  name rules as domains. Schema qualification is unsupported. DROP TYPE is
  limited to enums. Use DROP DOMAIN for domains.
- CREATE TYPE, ALTER TYPE and DROP TYPE self-commit. In an explicit
  transaction they return CS04003 without changing the catalog. PostgreSQL
  permits transactional ALTER TYPE but a newly added value of an existing
  enum is unusable until commit. CASCADE is unsupported (CK00001).
- Only ADD VALUE and RENAME VALUE are supported. PostgreSQL can renumber
  labels. Here keys never change and a full 32-byte gap raises CS02111.
  The complete definition must fit one 8,076-byte catalog record (CS05042), which
  can limit repeated additions sooner.
- PostgreSQL stores resolved enum constants by identity. Here a DEFAULT,
  frozen ADD COLUMN value, CHECK, generated expression, partial-index
  predicate, view, SQL function body or domain expression retains SQL text.
  RENAME VALUE refuses with CS03302 and names the dependent when it uses
  the enum and contains the old string literal. This check is conservative
  when the same literal also denotes ordinary text in that expression.
  A generated column or partial index can also depend on the spelling
  through a text conversion or function call. RENAME VALUE conservatively
  refuses these cases to preserve stored results and index membership.
  Remove or change that dependency before renaming.
- Composite types, range types and arrays of enums are unsupported.
  Both forms of enum_range (one or two arguments) require an array of
  enum values and raise CK00001.
- SQL-defined domains over an enum, stored generated columns, defaults,
  CHECK, partial indexes, views and SQL function signatures are supported.
  Virtual generated columns retain the domain restriction (CS03090).
  ALTER COLUMN TYPE to or from an enum is unsupported (CK00001).
  Named array element types such as mood[] are unsupported (CK00001).
  Array constructors and functions reject enum elements, search values and
replacements at bind time (CS02096). A compiled schema can name an externally
registered enum with `CustomType("mood")`. The document leaves the storage type
unknown and the engine resolves the name when executing the statement. CLR
enum defaults use numeric values with compatible storage.
- Row constructors are unsupported, including comparisons involving enums.
  `ROW(m, id) < ROW('busy', 2)` and row-wise IS DISTINCT FROM raise CS01016.
  The implicit form `(m, id) = ('busy', 2)` raises CS00003.
- COPY FROM is unsupported (CK00001). Ascending order defaults to NULLS FIRST
  and descending order to NULLS LAST, opposite to PostgreSQL. Specify NULL
  placement for portability.

## Type names (the `SqlTypeNames` table)

| SQL names | Shared type identity |
|---|---|
| `BOOLEAN`, `BOOL` | `Boolean` |
| `TINYINT` | `Int8` |
| `SMALLINT`, `INT2` | `Int16` |
| `INT`, `INTEGER`, `INT4` | `Int32` |
| `BIGINT`, `INT8` | `Int64` |
| `REAL`, `FLOAT4` | `Float32` |
| `FLOAT[(p)]` | `Float32` for p = 1..24; `Float64` for p = 25..53 or no argument |
| `FLOAT8`, `DOUBLE`, `DOUBLE PRECISION` | `Float64` |
| `DECIMAL[(p[,s])]`, `NUMERIC[(p[,s])]` | `Decimal` (single argument = precision) |
| `CHAR[(n)]`, `CHARACTER[(n)]`, `NCHAR[(n)]`, `NATIONAL CHAR[(n)]`, `NATIONAL CHARACTER[(n)]` | `Character` (bare forms have length one) |
| `VARCHAR[(n)]`, `TEXT[(n)]`, `NVARCHAR[(n)]`, `CHARACTER VARYING[(n)]`, `CHAR VARYING[(n)]`, `NCHAR VARYING[(n)]`, `NATIONAL CHAR VARYING[(n)]`, `NATIONAL CHARACTER VARYING[(n)]` | `String` |
| `BINARY[(n)]`, `VARBINARY[(n)]`, `BLOB[(n)]`, `BYTEA[(n)]`, `BINARY VARYING[(n)]` | `Binary` |
| `DATE` | `Date` |
| `TIME`, `TIME WITHOUT TIME ZONE` | `Time` |
| `TIMESTAMP`, `TIMESTAMP WITHOUT TIME ZONE`, `DATETIME`, `DATETIME2` | `DateTime` |
| `TIMESTAMPTZ`, `TIMESTAMP WITH TIME ZONE`, `DATETIMEOFFSET` | `DateTimeOffset` |
| `INTERVAL` | `TimeSpan` |
| `UUID`, `GUID`, `UNIQUEIDENTIFIER` | `Guid` |
| `JSON` / `JSONB` | `Json` / `JsonBinary` |
| `GEOMETRY` / `GEOGRAPHY` with optional subtype and SRID | `Geometry` / `Geography` |

DDL and CAST share one contextual type-name grammar, including case, whitespace and comments
between words (`double /*x*/ precision`). No additional words are reserved. CREATE TABLE,
both column ALTER forms, function signatures and domain bases resolve built-ins at parse time;
columns expose `SqlColumnDefinition.ResolvedType`. Unknown names remain engine-resolved domains.
All 21 current INFORMATION_SCHEMA DATA_TYPE spellings parse back to the same shared type,
including CHARACTER added by #1437. The catalog stores type identity and modifiers, not aliases.

`VARCHAR(MAX)`, `NVARCHAR(MAX)` and `VARBINARY(MAX)` mean unbounded String or Binary;
MAX is accepted only on these three spellings. NCHAR, NATIONAL CHAR and NATIONAL CHARACTER
are padded Character exactly like CHAR, including DATA_TYPE CHARACTER. Adding VARYING to any
of those three names selects unpadded String exactly like VARCHAR; bare varying forms are
unbounded. NATIONAL and VARYING remain usable as unquoted table and column names.
UNIQUEIDENTIFIER is UUID/Guid and takes no arguments. DATETIME and DATETIME2 are lexical TIMESTAMP aliases: SQL Server's
DATETIME 1753 lower bound and 1/300-second rounding are not emulated. DATETIMEOFFSET is
TIMESTAMPTZ. These aliases add no Unicode storage distinction: all character spellings store Unicode.

| Rejected spelling | Diagnostic and reason; replacement |
| --- | --- |
| TIME WITH TIME ZONE | CS00005: no shared storage type; use TIME WITHOUT TIME ZONE or TIMESTAMP WITH TIME ZONE |
| BIT, BIT(n) | CS00005: PostgreSQL bit-string meaning wins under D1; use BOOLEAN for truth values |
| SMALLDATETIME | CS00005: range and minute precision cannot be honored; use TIMESTAMP |
| SERIAL, BIGSERIAL, SMALLSERIAL, SERIAL2/4/8 | BY DEFAULT identity aliases; domain names remain excluded |
| INTERVAL field qualifiers | CK00001: field restrictions are not enforced; use bare INTERVAL |

### One-dimensional arrays

`T[]`, `T[n]`, `T ARRAY` and `T ARRAY[n]` declare the same type. The lower
bound is 1. The optional size has no effect. Elements may be any stored SQL
scalar including JSON and JSONB. Length, scale, precision and a character
collation apply to elements. For example, `VARCHAR(4)[] COLLATE case_insensitive`
allows any number of strings up to four characters each, subject to the
65,535 element limit and the statement memory budget.

`ARRAY[1,NULL,3]` infers a common element type. `ARRAY[]::INT[]` is empty,
`ARRAY[NULL]::INT[]` has one null element and `NULL::INT[]` is a null array.
An empty constructor requires a cast. Cast text with `'{1,NULL,3}'::INT[]`
and obtain the PostgreSQL output spelling with `::TEXT`. Braces enclose
comma-separated values. Double quotes protect empty strings, whitespace,
delimiters and literal `"NULL"`. A backslash quotes the following character.
Unquoted, unescaped NULL ignores case. Input discards unescaped surrounding
ASCII whitespace outside quotes. Output quotes values when needed and
escapes quotes and backslashes. COPY TO uses that output before COPY escaping.

Whole-array `=`, `<>`, `<`, `<=`, `>`, `>=` and `IS [NOT] DISTINCT FROM`
compare successive elements with their scalar comparison and collation.
A null element equals another null element and follows any present element.
Length breaks a tie. SQL NULL rules apply to a null array. ORDER BY,
DISTINCT, GROUP BY, hash joins, set operations, B-tree, UNIQUE and PRIMARY
KEY use this identity.

An array column can be subscripted directly. Parenthesize a computed array
expression, as in `(ARRAY[1,2,3])[2]` or `(@p)[1:2]`. An element access returns
NULL for a NULL array, a NULL index, an empty array or an out-of-range index.
A slice has inclusive bounds. Omission selects the corresponding end of the array,
so `a[:j]`, `a[i:]` and `a[:]` are valid. A supplied NULL bound returns NULL.
Bounds are clipped to the existing extent, and a reversed or disjoint interval
returns an empty array. Every nonempty slice starts at 1. Bounds use assignment
coercion to INTEGER. Chaining two bracket pairs in a single subscript or assigning
to a subscript in UPDATE raises CK00001. Use parentheses to apply a separate
subscript to a slice result.

The six standard comparison operators accept `x op ANY (a)` and `x op ALL (a)`.
`SOME` is a synonym for `ANY`. A NULL array yields NULL. An empty array yields
false for ANY and true for ALL, including with a NULL scalar. For a nonempty
array, ANY returns true on the first true comparison and ALL returns false on
the first false comparison. If no comparison decides the result, a NULL
comparison yields NULL. The Boolean result carries no collation. Array parameters
work with the same syntax, including `x = ANY (@p)`. Quantified array comparisons
run as residual predicates. Separate ordinary seek conditions can still use indexes.

| Operator | Array behavior |
| --- | --- |
| `a @> b` | Every element of `b` appears in `a`. |
| `a <@ b` | Every element of `a` appears in `b`. |
| `a && b` | The arrays share an element. |
| `a \|\| b` | Concatenate two arrays or append or prepend an element. |

Containment and overlap require matching element types and use scalar equality
under the effective collation. Duplicates are ignored. A NULL element matches
nothing, including another NULL element. Each predicate propagates a NULL array.
`@>` and `<@` also accept pairs of JSONB values. A mix of JSONB and SQL arrays,
or incompatible SQL operands, raises CS02055.
The three operators compare elements in pairs, and one comparison of two arrays
takes at most 1,000,000 steps (CS05094).

Concatenation resolves compatible types to a common element type. Given an array
operand, an untyped string on the other side is array input and an untyped NULL
is a NULL array. In array-to-array concatenation, a NULL or empty array is an
identity for a present array, and two NULL arrays yield NULL. An explicitly
typed scalar NULL appends or prepends a NULL element. A NULL array paired with
a typed element produces a singleton, including when the element is NULL.
Prepend preserves the input's lower bound of 1, as PostgreSQL 16 does for
arrays that start at 1.

| Function | Result |
| --- | --- |
| `cardinality(a)` | Element count, including NULL elements. An empty array gives zero. |
| `array_length(a, dimension)` | Length of dimension 1. An empty array, a NULL dimension or any other dimension gives NULL. |
| `array_position(a, value [, start])` | First matching one-based index at or after `start`, or NULL. Positions less than 1 start at 1. |
| `array_positions(a, value)` | An INTEGER array of all matching indexes in increasing order. A present array without a match gives an empty array. |
| `array_append(a, value)`, `array_prepend(value, a)`, `array_cat(a, b)` | The three concatenation forms, selected explicitly. |
| `array_remove(a, value)`, `array_replace(a, value, replacement)` | Remove all matches or replace each in its original position. |
| `array_to_string(a, delimiter [, null_string])` | Join element output spellings with a delimiter. Skip NULL elements unless a non-NULL placeholder is supplied. A NULL delimiter gives NULL. |
| `string_to_array(text, delimiter [, null_string])` | Split literal delimiter occurrences, replacing fields equal to a supplied non-NULL placeholder with NULL. A NULL delimiter splits into Unicode characters, an empty delimiter makes one field, and empty input gives an empty array. A NULL input gives NULL. |

Search, remove and replace use NULL-safe equality. Their scalar arguments can
supply the element type when the array argument is an untyped literal. For `array_position`, a
NULL array or empty array gives NULL. Searching for NULL in a present array
without NULL elements also gives NULL. Once a search needs a start position,
an explicit NULL start raises CS02099 / 22004. `array_positions` and all
other array-reading functions in the table propagate a NULL array except
append, prepend and cat, which follow their concatenation rules.

The reference is PostgreSQL [REL_16_15](https://github.com/postgres/postgres/tree/REL_16_15).
Cohesion has one dimension and lower bound 1. Nested arrays and explicit input
bounds raise CS02096 or the enclosing syntax code. Array predicates and search
also use the existing Cohesion text comparison for JSON elements, which
PostgreSQL JSON lacks. Cohesion treats VARCHAR and TEXT as the same storage
type, including for array operator resolution. Implicit scalar casts, temporal
input and output, collation precedence and element formatting follow the
existing Cohesion scalar dialect. String splitting uses ordinal delimiter and
placeholder matching. Cohesion also exposes TINYINT arrays and the JSONB-array
key-operator form. Array creation is limited to 65,535 elements (CK02007) and
the available statement grant (CS05067).

Partial indexes require an identical bound predicate. They infer no
containment, overlap or quantified relationships. A CHECK supplies no evidence
for a seek, even when the query reads the table through a view.

Arrays of vectors, enums and domains, domains over arrays, multidimensional
types, element-level indexes and compiled or code-first array declarations
remain outside the dialect. CS02096 covers untyped empty constructors and
unsupported CLR arrays. Other refusals use the enclosing syntax, binding or
unsupported-feature code.

#### Collecting array elements

`array_agg([ALL | DISTINCT] expression [ORDER BY ...]) [FILTER (WHERE ...)]`
collects one element per accepted row, including NULL. With no accepted
rows it returns SQL NULL. GROUP BY gives each group its own array. Supply
a typed argument, for example `NULL::INT`. Bare NULL and untyped string
literals are ambiguous (CS01006). Ordering inside the call defaults to
NULLS LAST ascending and NULLS FIRST descending. DISTINCT keeps one
NULL, orders by the argument by default, and requires any explicit order
key to match the argument. PostgreSQL JSON lacks ordering, so DISTINCT
on JSON or sorting the aggregate by JSON raises CS05032. JSONB is sortable.

`array_agg(x) FILTER (WHERE p) OVER (PARTITION BY k ORDER BY n)` collects
the current window frame. As in PostgreSQL 16, DISTINCT and ordering inside
the call are unavailable with OVER (CS05032). Ordered-set and hypothetical
forms are unsupported.

`ARRAY(SELECT ...)` collects exactly one projected column (CS05013) in
the query's output order after OFFSET and LIMIT. It retains NULL rows and
returns a typed empty array for no rows. Scalar subquery scope and correlation
rules apply. A VALUES list can supply the rows. The query and window
ORDER BY clauses use the ordinary dialect defaults of NULLS FIRST ascending
and NULLS LAST descending. Specify NULL placement to reproduce PostgreSQL's
opposite defaults. Ordering inside `array_agg` uses PostgreSQL's defaults.
PostgreSQL can add an extra dimension when collecting arrays. Both constructors here report CS02096
for an array operand, including on empty input. Both enforce CK02007 for
excess elements and CS05067 for the statement memory grant.

~~~sql
SELECT ARRAY(SELECT x FROM unnest(a) AS u(x) ORDER BY x DESC NULLS LAST LIMIT 3)
FROM items;

SELECT array_agg(x ORDER BY n)
FROM unnest(ARRAY[3,NULL,1]) WITH ORDINALITY AS u(x,n);
~~~

#### Persisting arrays

Row expressions can use array columns, literals, constructors, casts, subscripts,
slices, operators, quantified comparisons and scalar functions. Stored SQL uses
the same canonical rendering and rebinding rules as scalar definitions. An
array parameter or result retains its element type across reopen. Overloads
such as `f(INTEGER[])` and `f(TEXT[])` have separate identities. A SQL function result must be assignable to its
declared array type (CS03301). Write a cast for explicit-only conversion.

| Context | Array expressions and restrictions |
| --- | --- |
| Column or table CHECK | Immutable Boolean row expressions. FALSE violates the constraint (CS03038). TRUE and NULL pass. CHECK accepts casts to or from arrays, casts of subscripts and built-in casts on constructor elements. Other scalar casts retain the declaration restriction. Subqueries use CS01075 and aggregates use CS05057. |
| DEFAULT | Variable-free scalar expressions, including brace literals and arrays returned by functions. The usual DEFAULT volatility and evaluation rules apply. Subqueries use CS01076 and aggregates use CS05013. |
| STORED generated column | Immutable expressions of the current row. The result may itself be an array. Subqueries, aggregates and non-immutable functions use CS03087. |
| VIRTUAL generated column | Array output, array column inputs and array syntax remain unsupported (CK00001). PostgreSQL 16 has no VIRTUAL columns. |
| View | Array projections preserve the element descriptor, including modifiers. A replacement must preserve that descriptor (CS03033). Normal SELECT rules govern `array_agg`, `ARRAY(query)` and `unnest` in FROM. |
| SQL function | Array parameters, scalar array results and array columns in SETOF and TABLE results. SQL query bodies can use the same aggregate, array query and FROM forms as other queries. A relational body still requires STABLE or VOLATILE. |
| Partial index | Immutable row expressions. A single row-local `ARRAY(SELECT expr)` becomes `ARRAY[expr]`. PostgreSQL forbids subqueries here. Relational queries retain the index restriction (CS05091). |

`unnest` in a scalar position uses CS01094, including in CHECK, DEFAULT and
generation. PostgreSQL also allows set-returning functions in a SELECT list.
Use a FROM item here. For example, this function returns an empty array for an
empty input. A scalar subquery containing `array_agg` would return SQL NULL.

```sql
CREATE FUNCTION sorted_values(a INTEGER[]) RETURNS INTEGER[] STABLE
RETURN ARRAY(SELECT x FROM unnest(a) AS u(x) ORDER BY x NULLS LAST);
```

All eleven scalar functions above, `regexp_match` and `regexp_split_to_array`
are IMMUTABLE. With fixed output conventions the engine also treats
`array_to_json`, `to_json` and `to_jsonb` as IMMUTABLE. PostgreSQL 16 marks
`array_to_string` and those three JSON conversions STABLE. Cohesion enforces
immutability in CHECK (CS03059), while PostgreSQL assumes it. Wrapping a STABLE
call in an array constructor still fails the immutability check.

The aggregate, array query and function scans provide no partial-index
implication or outer-join simplification. A statement with a function scan
in FROM bypasses the plan cache.

PostgreSQL's grammar anchors the numeric, character and temporal spellings
(`src/backend/parser/gram.y:14923-15016,15081-15181`, local reference clone). Every national
character spelling has optional VARYING (`gram.y:15130-15140`).

Coercion rules are an engine concern (planner/executor); the language layer
guarantees only that declared names resolve to shared type identities so every
model orders and stores values identically.

**A name that is not in this table** (phase E3) is not an error of the language
layer: a SQL engine resolves it against its type catalog, where an application
registers domains (`SqlType.CreateDomain`, `SqlDatabaseEngineBuilder.Types`). DDL
(`CREATE TABLE`, `ALTER TABLE ADD COLUMN`) and `CAST` read a built-in name from this
table first and fall back to the engine's domains for any other name; a domain takes
no type arguments. A name neither resolves fails while planning with `CS02010`
(SQLSTATE 42704), the same over an empty table as over a populated one. A column of
a domain stores its base type and keeps the domain's name in the catalog; every
write that assigns the column, its INSERT default included, and every `CAST` to the
domain applies the base type's length, precision and scale, then evaluates the
domain's check, of which only FALSE refuses the value (`DOMAIN constraint 'email' on
'dbo.contacts' was violated.`, a `SqlConstraintViolationException` of kind `DOMAIN`,
which a `CAST` raises too, with an empty table). Plain columns and domain base types
use the same bounds, described next. A native domain's name is an ASCII identifier. SQL-defined
domains and functions may use delimited names containing punctuation, such as `"positive.type:amount"`.
Function parameters, results, columns and CAST targets resolve the same domain name ignoring case.
In a full `ALTER COLUMN` definition, double-quote a type named `TYPE` in any case, as in
`ALTER COLUMN Value "Type" NULL`. The other action words cannot name a type.

## Type modifiers at declaration (#1438)

Every type spelling uses these ranges: CREATE TABLE, ALTER TABLE ADD COLUMN,
ALTER TABLE ALTER COLUMN, CREATE DOMAIN, CREATE FUNCTION parameters and RETURNS,
CAST and declared scripts. The compiled schema and SDK use column type verbs
with the same length, precision and scale limits.

| Type names | Accepted arguments | No arguments |
| --- | --- | --- |
| NUMERIC, DECIMAL | Precision p = 1..28; optional scale s = 0..p; omitted scale is zero | No declared precision or scale; values must still fit System.Decimal |
| CHAR, CHARACTER, NCHAR, NATIONAL CHAR, NATIONAL CHARACTER | One length n = 1..10485760 Unicode scalar values | CHAR(1) |
| VARCHAR, TEXT, NVARCHAR and varying character spellings | One length n = 1..10485760 Unicode scalar values; MAX on VARCHAR/NVARCHAR | No declared length limit |
| BINARY, VARBINARY, BLOB, BYTEA, BINARY VARYING | One length n = 1..10485760 bytes; MAX on VARBINARY | No declared length limit |
| FLOAT | One binary precision p = 1..53: 1..24 resolves to REAL (Float32), 25..53 to DOUBLE PRECISION (Float64) | Float64 |
| TIME, TIMESTAMP, TIMESTAMPTZ, INTERVAL; DATETIME, DATETIME2, DATETIMEOFFSET and time-zone spellings | One nonnegative precision is recognized but unsupported (CK00001), including 7 | The type's normal meaning |
| INTERVAL field qualifiers | YEAR, MONTH, DAY, HOUR, MINUTE, SECOND and the ranges below are recognized but unsupported (CK00001); only SECOND accepts `(p)` | Bare INTERVAL keeps its normal meaning |
| Every other built-in type and every domain | None (INT(5), BOOLEAN(1) and domain(1) are invalid) | The type's normal meaning |

Except for the three MAX aliases, arguments are one or two unsigned integer literals within Int32; negative, fractional,
overflowing, empty or extra arguments are invalid. CHAR and CHARACTER share the length validator
with VARCHAR, but have their own padded type identity. The explicit string
ceiling follows PostgreSQL's anychar_typmodin (src/backend/utils/adt/varchar.c:33-57)
and MaxAttrSize (src/include/access/htup_details.h:620-626). The same ceiling for binary
makes explicit bounded declarations consistent; a bound does not allocate a buffer.
Unbounded VARCHAR and the other unbounded aliases remain unbounded. The numeric ceiling
is Cohesion's System.Decimal policy, rather than PostgreSQL's wider NUMERIC range
(src/backend/utils/adt/numeric.c:1332-1397). Types without modifiers follow PostgreSQL's
refusal in src/backend/parser/parse_type.c:358-365.

A built-in, application or SQL function that declares a `NUMERIC(p,s)` result applies
the same rule as column assignment. After any implicit widening, it rounds to scale
`s` with ties away from zero and then checks precision `p`. A rounded value with
more than `p - s` integer digits raises `CS02002`. This applies to aggregate results
and to values already represented as Decimal.

FLOAT follows PostgreSQL's storage selection (src/backend/parser/gram.y:14991-15016).
FLOAT(0) reports that precision must be at least 1 bit; FLOAT(54) and greater report that
precision must be less than 54 bits. Both are CS00005 and name the declaration or CAST target.
The catalog reports the resolved type; binary precision is not retained as a decimal modifier.
REAL/FLOAT4 and DOUBLE/FLOAT8 do not take arguments. Function overloads use the resolved storage
type, so FLOAT(24) is a REAL signature and FLOAT(53) is a DOUBLE signature.

**PostgreSQL difference: temporal precision is recognized, not supported.** TIME(p), TIMESTAMP(p),
TIMESTAMPTZ(p), INTERVAL(p), DATETIME(p), DATETIME2(p) and DATETIMEOFFSET(p) report CK00001, naming both the
object and precision modifier, including in CAST and declared scripts. The engine does not yet
implement fractional-second rounding and never silently ignores a precision. PostgreSQL admits
these modifiers (gram.y:15146-15181 and timestamp.c:1051-1110), and reduces precision above six
with a warning (date.c:57-81; timestamp.c:110-132). A single unsigned Int32 precision above six
is therefore also unsupported here. Malformed argument lists remain CS00005, including empty,
negative, nonnumeric and excess arguments before WITH TIME ZONE. Declarations and CAST report
only the modifier error for those lists; the temporal suffix never adds an unsupported-WITH
diagnostic. A well-formed precision still reports CK00001 with or without that suffix.
The schema builder's temporal type verbs take no precision argument.
Every temporal precision, including 7, remains CK00001; #1509 is the rounding follow-up.

**PostgreSQL difference: interval field qualifiers are recognized but unsupported.** The complete
recognized set is YEAR, MONTH, DAY, HOUR, MINUTE, SECOND, YEAR TO MONTH, DAY TO HOUR,
DAY TO MINUTE, DAY TO SECOND, HOUR TO MINUTE, HOUR TO SECOND, and MINUTE TO SECOND.
SECOND, including the last field of a range, may carry one unsigned Int32 precision `(p)`.
PostgreSQL accepts these forms (`src/backend/parser/gram.y:15197-15267`); Cohesion does not yet
implement their field restriction/truncation or precision rounding. Every declaration site and
CAST therefore reports CK00001 naming the object and complete qualifier, with or without
precision. Declared scripts receive the same refusal. The compiled schema's
`IntervalType()` takes no qualifier.
Malformed arguments remain CS00005; invalid ranges such as YEAR TO DAY remain CS00003 in SQL.
Delimited domain names such as `"INTERVAL DAY"` remain identifiers, not field qualifiers.

Invalid modifiers produce CS00005 before execution, naming the column, domain, function
parameter or return type, or CAST target. In process the text execution API throws
DatabaseParseException; Database.Sql.Client receives ParseFailure with CS00005 and the
same object name in its message, and ConnectionUsable stays true. Malformed surrounding
statement syntax remains CS00003. Build parses static scripts before opening databases and
supplied scripts after opening their database. Both preserve CS00005. Schema builders and compiled schema
validation use SqlSchemaValidationException with UnsupportedType and the table/column
or domain name; Sdk.Database uses COHDBSDK106 at the source location. CS03201 through CS03204
and CS03206 describe script receipts, execution and supplier errors.

Raw compiled decimal columns and domains with precision but no scale normalize to scale zero
before validation and hashing, just like SQL and CAST resolution. They apply, re-apply, verify
and reopen with the same metadata as an explicit zero scale; bare decimals remain unconstrained.

The supported alteration is the full definition, for example
ALTER TABLE t ALTER COLUMN c NUMERIC(28,2). PostgreSQL's ALTER COLUMN c TYPE ...
form executes with optional COLLATE and USING (#1447). Function overload identity and invocation semantics are
unchanged apart from FLOAT(p)'s resolved storage selection.

## Declared bounds on writes (#1418)

INSERT VALUES, INSERT ... SELECT and UPDATE apply a destination column's declared
length, precision and scale. Numeric text rounds to a declared scale before
conversion to its storage type; other values are bounded after conversion.
DEFAULT validation uses the same rule, including CREATE
TABLE defaults and ADD COLUMN's existing-row backfill. Domain checks see the
bounded value. NULL remains NULL, subject to the column's nullability and the
domain's check. Comparison literals retain their comparison meaning. A value between
two stored values supplies a range boundary. The SQL comparer decides whether the
converted value belongs in that range. Equality with an unrepresentable value has no
matching key. When conversion cannot establish a boundary the residual decides.
Character join probes retain the complete text, since strings of different
lengths can compare equal under the index's collation.

- **VARCHAR(n), CHAR(n), CHARACTER(n), TEXT(n):** length counts Unicode scalar
  values, so a supplementary character is one character. If a value is longer than
  n, assignment accepts it only when everything past n is an ASCII space (U+0020),
  discarding those spaces. Other excess characters fail with `CS02012`, SQLSTATE
  22001 (`value too long for type character varying(n)`). Explicit CAST truncates to
  n characters instead. PostgreSQL makes the same assignment/explicit distinction
  in `varchar()` and `bpchar()` (`src/backend/utils/adt/varchar.c:264-268`,
  `:605-647`). A bound never splits a surrogate pair. Bare VARCHAR and TEXT have no
  declared length limit.
- **CHAR padding:** CHAR and CHARACTER are the distinct shared `Character` type. A short
  value stores and returns ASCII spaces through n Unicode scalar values. Bare CHAR is CHAR(1).
  Comparison, sorting, grouping, DISTINCT, hashes, index keys, UNIQUE/primary keys and CHAR foreign
  keys ignore trailing U+0020 before applying the collation; tabs and nonbreaking spaces remain
  significant. An untyped string literal or bound parameter compared with CHAR acquires CHAR
  comparison semantics without assignment truncation. A simple CASE literal input remains TEXT,
  as PostgreSQL forces it to TEXT before comparing WHEN values (src/backend/parser/parse_expr.c:1668-1669).
  A typed VARCHAR/TEXT operand retains its
  spaces, with the CHAR side converted to text. CHAR-to-TEXT/VARCHAR casts strip trailing spaces;
  CHAR-to-CHAR casts repad to the target length. Concatenation converts CHAR to text first, so
  `CAST('a' AS CHAR(3)) || 'b'` yields `'ab'`. LENGTH ignores padding and counts Unicode scalar
  values for CHAR (TEXT/VARCHAR LENGTH also counts Unicode scalars, #1120).
  LIKE sees the stored padded left operand; its pattern is text, so a CHAR pattern is stripped.
  Thus CHAR(3) 'a' fails LIKE 'a', but matches LIKE 'a  ' and LIKE 'a%'. There is no separate
  pattern operator class or OCTET_LENGTH builtin in this dialect. The LIKE wildcard
  advances by Unicode scalar under all three collations. PostgreSQL's bpchar pattern
  ordering operators trim spaces too; they do not define LIKE's input conversion.
  Native scalar and aggregate CHAR arguments apply their declared lengths even when an argument
  is already CHAR, before STRICT skips a NULL row. A native domain check also receives the
  CHAR width its own parameter declares. CHECK accepts CHAR-returning functions in character
  comparisons, BETWEEN and IN. Runtime unary-sign errors report Character, as planning errors do.
  Domains over CHAR, CHAR function parameters
  and scalar CHAR results retain and enforce their declared
  length, including after reopen. This differs from PostgreSQL function signatures, which discard
  typmods when resolving parameter/result type OIDs (functioncmds.c:114, :250, :276).
  Mixed CHAR and TEXT/VARCHAR CASE or COALESCE results use TEXT and strip CHAR branches.
  BETWEEN resolves each comparison independently (`src/backend/parser/parse_expr.c:1325-1341`),
  so `'a ' BETWEEN CAST('a' AS CHAR(3)) AND CAST('a' AS TEXT)` returns FALSE.
  IN binds candidates containing table-column references as independent comparisons, including references
  inside calls, casts and other expressions (`parse_expr.c:1163-1176,1253-1295`). For a table column
  `c CHAR(3)` containing `'a'`, `'a ' IN (c, CAST('b' AS TEXT))` therefore returns TRUE, like its
  `= OR =` expansion. Only when more than one remaining candidate has no table-column reference does IN
  choose a common character type, considering the left operand first (`:1182-1190`). The first
  non-unknown CHAR/TEXT/VARCHAR type wins: the one-way implicit-cast replacement rule in
  `parse_coerce.c:1397-1440` cannot replace any of these with another, because
  `src/include/catalog/pg_cast.dat:313-325` permits implicit casts in both directions. Untyped string
  literals/statement parameters do not set the type; all-unknown inputs use TEXT (`parse_coerce.c:1444-1456`).
  SQL function parameters and domain VALUE are typed values in that common group, including when
  nested inside calls or other expressions. PostgreSQL binds them as `Param`
  (`src/backend/executor/functions.c:491-505`) and `CoerceToDomainValue`
  (`src/backend/commands/typecmds.c:3603-3618`), neither a table Var. Consequently
  `'a ' IN (CAST('b' AS TEXT), p)` returns FALSE for a CHAR parameter `p` containing `'a'`.
  A domain `CHECK ('a ' IN (text_b(), VALUE))`, where `text_b()` returns TEXT `'b'`, rejects
  `'a'` for the same reason: the common TEXT comparison sees trimmed CHAR `'a'`.
  Domain CHECK rejects FALSE and accepts UNKNOWN (`execExprInterp.c:4498-4508`).
  Thus `'a ' IN (CAST('b' AS CHAR(3)), CAST('a' AS TEXT))` returns TRUE; reversing those candidates
  returns FALSE. VARCHAR first preserves significant text spaces too. A CHAR left operand wins
  before either: `CAST('a' AS CHAR(3)) IN ('a ', CAST('b' AS TEXT))` returns TRUE. Common coercion
  applies no operand's declared length (`parse_coerce.c:1583-1585`); CHAR equality ignores trailing
  spaces on both sides (`varchar.c:746-776`), while TEXT equality retains them (`varlena.c:1429-1480`).
  Full-definition ALTER COLUMN validates every CHAR length change, widening included, and refuses changes that
  would repad existing non-null values. An unchanged length can change nullability when existing
  values satisfy it. Empty or all-null columns can change length. Explicit TYPE rewrites repad values.
  Branch string literals retain this dialect's TEXT identity, unlike PostgreSQL's unknown literals.
  CHARACTER VARYING is accepted as VARCHAR; bpchar and character typed-string prefixes
  remain excluded. See [Type names](#type-names-the-sqltypenames-table) and [Literals](#literals).
  The overflow code is CS02012/22001; its shared message still names character varying(n).
  PostgreSQL anchors: varchar.c:130 (input), :219 (padded output), :271 (explicit coercion),
  :673-712 (trimmed LENGTH versus padded octet length), :746, :912, :933, :991 (comparison,
  sorting and hashing), :1112-1119 (pattern ordering); pg_cast.dat:318-325 and pg_proc.dat:1178
  (trimmed text conversion), pg_proc.dat:3669-3670 (bpcharlike uses textlike),
  gram.y:15114-15119 (bare CHAR defaults to one). Paths are under PostgreSQL src/backend/utils/adt,
  src/include/catalog, src/backend/commands and src/backend/parser respectively.
- **NUMERIC(p,s), DECIMAL(p,s):** round to s fractional digits, with midpoint ties
  away from zero, then reject a rounded magnitude of `10^(p-s)` or more with
  `CS02002`, SQLSTATE 22003 (`numeric field overflow`). NUMERIC(p) and DECIMAL(p)
  mean scale zero. For NUMERIC(3,2), `1.235` becomes `1.24`, `-1.235` becomes `-1.24`,
  and `9.995` fails because it rounds to `10.00`. CAST uses the same numeric rule.
  Text is rounded directly from all its digits before conversion to `System.Decimal`,
  so `'1.23499999999999999999999999995'` becomes `1.23` in NUMERIC(4,2), and
  `'9.94999999999999999999999999999'` becomes `9.9` in NUMERIC(2,1). Only the rounded
  value must fit Decimal exactly; rounding to Decimal's capacity first would change
  both answers. This applies equally to quoted literals, string parameters,
  text-source INSERT ... SELECT, UPDATE, CAST, DEFAULT and ADD COLUMN backfill,
  for plain columns and domain base types. A REAL or DOUBLE rounds in the same
  way from the digits it prints: the DOUBLE `2.675` becomes `2.68` in NUMERIC(10,2),
  although its binary value lies just below the midpoint. An assignment to bare
  NUMERIC takes the nearest Decimal of these digits, while an explicit CAST to it
  refuses digits past the 28th decimal place.
  PostgreSQL rounds before checking precision in `apply_typmod`
  (`src/backend/utils/adt/numeric.c:7693-7750`), with midpoint handling in
  `round_var` at `:11720-11748`. Bare NUMERIC/DECIMAL requires text to fit the existing
  `System.Decimal` representation exactly, without rounding. An unrepresentable
  unscaled value, or a rounded value that still cannot fit Decimal exactly, fails
  with `CS02002` too. Numeric text follows CAST's grammar: surrounding whitespace
  and a leading `+` or `-` are accepted; exponent notation such as `'1.5e2'`,
  grouping, and a decimal point without digits on both sides are rejected.
  Unquoted SQL numeric literals retain their separate lexical rules.
  The stored value has exactly the declared number of
  [digits after the decimal point](#digits-after-the-decimal-point).
  Scale 28 needs no rounding of a value Decimal can hold. Declaration validation
  rejects precision outside 1..28 or scale outside 0..precision.

Bounds are checked before DML writes or DDL publication, so a failing statement
stores no partial rows or added column. Its code leads the `DatabaseException`
message in process and the `ExecutionFailure` message over the wire; the SQL
client's `SqlClientException` retains `ConnectionUsable = true`. Earlier successful
statements of an explicit transaction remain available to commit or roll back.
The shared rule corrects the earlier CAST, DEFAULT and domain behavior too: CAST
now truncates character values, and all four paths round NUMERIC to its scale.

## Digits after the decimal point

A NUMERIC value has a number of digits after its decimal point, its scale. `7`, `7.0` and `7.00`
are the same number with different digits. A result shows the digits of the value, in process,
in messages to a client and as text.

- A column, an array element or a CAST with a declared scale has exactly that many digits.
  NUMERIC(10,2) returns `0.50` for `0.5`, and NUMERIC(20) returns `7`.
- A column without a declared scale returns the digits that were written: `7.0` stays `7.0`.
- Comparisons ignore the digits. `1.5` and `1.50` are equal in WHERE, joins, GROUP BY, DISTINCT,
  primary and unique keys, foreign keys and index lookups. GROUP BY and DISTINCT return the digits
  of one of the equal values.
- An UPDATE that changes only the digits of a referenced key runs the ON UPDATE action. CASCADE
  writes the new digits to the referencing rows, and RESTRICT refuses the statement.

These rules are PostgreSQL's. The digits of a calculated NUMERIC value:

| Expression | Digits after the decimal point | PostgreSQL 16 |
| --- | --- | --- |
| A literal, or CAST of text to NUMERIC | As written | Same |
| `a + b`, `a - b`, `a % b`, MOD | The larger number of the two operands | Same |
| `a * b` | The sum of both operands | Same |
| `-a`, ABS, MIN, MAX, GREATEST, LEAST, COALESCE, CASE | Those of the returned value | Same |
| SUM | The largest number of all inputs | Same |
| ROUND(a), CEIL, FLOOR | None | Same |
| ROUND(a, s) with s from 0 | s, at most 28 | s |
| `a / b`, AVG | As many as the exact quotient needs, up to 28: `1.00 / 4` is `0.25` | At least 16 significant digits: `0.25000000000000000000` |
| POWER with an integer exponent | Those of the repeated product: `POWER(1.50, 2)` is `2.2500` | At least 16 significant digits: `2.2500000000000000` |
| VAR_POP, VAR_SAMP, STDDEV_POP, STDDEV_SAMP | As many as fit, up to 28 | At least 16 significant digits |
| EXTRACT of SECOND or EPOCH | As many as the value needs, up to 7: `30` | 6: `30.000000` |

A quotient keeps at least the difference between the digits of `a` and `b`, so `7.00 / 7` is
`1.00`. PostgreSQL rounds `n / 3` for 7 to `2.3333333333333333`, and Cohesion returns
`2.3333333333333333333333333333`. A result with more than 28 digits after the decimal point, or
more digits than [NUMERIC](#declared-bounds-on-writes-1418) holds, is rounded to those that fit.
SQRT, EXP and LN return DOUBLE PRECISION.

## Explicit conversion (`CAST`, #1022, E3)

A target that is a built-in type name resolves through `SqlTypeNames` into
`DatabaseTypeInfo`, with the shared declaration modifier checks: every built-in
type is a valid target. Any other name is left to the engine's type catalog (a
domain or enum, or `CS02010` while planning). Which conversions exist is the engine's
**cast registry** (phase E3), PostgreSQL's `pg_cast` (`castfunc`, `castcontext`): the
engine's own conversions and an application's casts, to and from its domains and
between built-in types the engine does not convert, are entries of the same
registry, and `CAST` applies an entry of any context. A `CAST` picks the entry by
the operand's storage type at run time, preferring a cast from the operand's domain
when the plan knows it (a column of a domain, or a `CAST` to one, under any
`COLLATE`; any other expression over a domain's value has the base type, so
`CAST(COALESCE(amount, 0) AS TEXT)` runs the base type's cast where
`CAST(amount AS TEXT)` runs the domain's), and for a domain target a cast to the
domain before one to its base type; a value that already has the target's storage
type needs no entry, and a value of a domain cast to that same domain takes none.
Then the target's length, precision and scale apply, then a domain target's check.
The 21×21 matrix below lists built-in conversions for non-NULL values. Y permits the pair.
A dash rejects it unless an application registers a cast. CHAR has its own identity;
TEXT covers VARCHAR and the varying national character spellings, and BYTEA covers
BINARY/VARBINARY. The shared type-name grammar owns all aliases and modifiers.

| Source \ target | BOOLEAN | TINYINT | SMALLINT | INTEGER | BIGINT | REAL | DOUBLE | NUMERIC | TEXT | BYTEA | DATE | TIME | TIMESTAMP | TIMESTAMPTZ | INTERVAL | UUID | JSON | JSONB | CHAR | GEOMETRY | GEOGRAPHY |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| BOOLEAN | Y | – | – | – | – | – | – | – | Y | – | – | – | – | – | – | – | – | – | Y | – | – |
| TINYINT | – | Y | Y | Y | Y | Y | Y | Y | Y | – | – | – | – | – | – | – | – | – | Y | – | – |
| SMALLINT | – | Y | Y | Y | Y | Y | Y | Y | Y | – | – | – | – | – | – | – | – | – | Y | – | – |
| INTEGER | – | Y | Y | Y | Y | Y | Y | Y | Y | – | – | – | – | – | – | – | – | – | Y | – | – |
| BIGINT | – | Y | Y | Y | Y | Y | Y | Y | Y | – | – | – | – | – | – | – | – | – | Y | – | – |
| REAL | – | Y | Y | Y | Y | Y | Y | Y | Y | – | – | – | – | – | – | – | – | – | Y | – | – |
| DOUBLE | – | Y | Y | Y | Y | Y | Y | Y | Y | – | – | – | – | – | – | – | – | – | Y | – | – |
| NUMERIC | – | Y | Y | Y | Y | Y | Y | Y | Y | – | – | – | – | – | – | – | – | – | Y | – | – |
| TEXT | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y |
| BYTEA | – | – | – | – | – | – | – | – | Y | Y | – | – | – | – | – | – | – | – | Y | Y | Y |
| DATE | – | – | – | – | – | – | – | – | Y | – | Y | – | Y | Y | – | – | – | – | Y | – | – |
| TIME | – | – | – | – | – | – | – | – | Y | – | – | Y | – | – | Y | – | – | – | Y | – | – |
| TIMESTAMP | – | – | – | – | – | – | – | – | Y | – | Y | Y | Y | Y | – | – | – | – | Y | – | – |
| TIMESTAMPTZ | – | – | – | – | – | – | – | – | Y | – | Y | Y | Y | Y | – | – | – | – | Y | – | – |
| INTERVAL | – | – | – | – | – | – | – | – | Y | – | – | Y | – | – | Y | – | – | – | Y | – | – |
| UUID | – | – | – | – | – | – | – | – | Y | – | – | – | – | – | – | Y | – | – | Y | – | – |
| JSON | Y | Y | Y | Y | Y | Y | Y | Y | Y | – | – | – | – | – | – | – | Y | Y | Y | – | – |
| JSONB | Y | Y | Y | Y | Y | Y | Y | Y | Y | – | – | – | – | – | – | – | Y | Y | Y | – | – |
| CHAR | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | Y | – | – |
| GEOMETRY | – | – | – | – | – | – | – | – | Y | Y | – | – | – | – | – | – | – | – | – | Y | Y |
| GEOGRAPHY | – | – | – | – | – | – | – | – | Y | Y | – | – | – | – | – | – | – | – | – | Y | Y |

Identity conversions still apply target bounds. A pair without a conversion fails
with CS02011, naming CAST and both SQL types. When the source is static (a
column, typed literal, nested CAST, predicate, resolved call, scalar subquery, or a
CASE, COALESCE, unary-sign or arithmetic result the binder can infer), planning rejects
the pair before reading any rows, including empty input and NULL-valued columns.
This uses the existing binder inference (PostgreSQL src/backend/parser/parse_expr.c:2764-2788).
Parameter-dependent result types are checked when evaluated, including CASE result arms
and polymorphic calls; parameters used only in CASE conditions leave its static result type
intact. NULLIF now executes as an evaluator form; its result participates in the same CAST signature checks (#1120).
A NULL operand returns NULL with target metadata; it does not bypass a statically
unsupported pair or invalid target. SQL integer literals are Int32 when they fit, otherwise Int64, and fractional
literals are Decimal, including exponent and leading decimal-point forms. To
supply a floating operand, cast text to REAL or DOUBLE first.

- **Contexts.** Each built-in entry carries PostgreSQL's context for the same pair
  (`src/include/catalog/pg_cast.dat`): widenings among the numbers implicit,
  narrowings and conversions to text assignment, conversions from text explicit. In
  this iteration only `CAST` consults the registry; assignment coercion and overload
  resolution keep their own rules, so a literal string still does not reach a DATE
  function parameter without a `CAST` (`day_of_year(CAST('2026-02-01' AS DATE))`).
- **Temporal input** calls the public strict literal readers in `SqlLiteralText`,
  trimming surrounding whitespace. DATE, TIME, TIMESTAMP, TIMESTAMPTZ and INTERVAL
  use the [typed-literal grammar](#literals); a TIMESTAMP input containing an offset
  is rejected. INTERVAL input is day-time only; year-month fields fail, and bare signed
  numbers such as '12' mean seconds (PostgreSQL datetime.c:3625-3657). Plain-string TIME and
  INTERVAL assignment use these same readers on INSERT, UPDATE, INSERT ... SELECT and
  DEFAULTs, including domain columns. TIME accepts single-digit hours, AM/PM, a trailing dot,
  and discarded written zones under the typed-literal grammar above. INTERVAL day-dot-clock
  input such as '1.02:03:04' fails.
  INTERVAL accepts unit/clock strings and ISO day-time durations. In particular, assigning
  '12' now stores twelve seconds rather than twelve days (#1422). Compiled schema TimeSpan defaults
  render signed total seconds with a `seconds` unit, preserving the exact duration.
  All zone-dependent temporal conversions follow the
  [timestamp normalization rule](#timestamp-normalization-1110).
  TIMESTAMP to DATE/TIME extracts fields. INTERVAL to TIME requires
  `0 <= interval < 24 hours`; it never wraps. UUID input uses invariant Guid parsing.
- **Floating input and exact targets:** REAL/DOUBLE text accepts invariant
  `NumberStyles.Float` syntax without grouping, including NaN, Infinity and
  -Infinity. Finite text that overflows to infinity or nonzero text that underflows
  to zero fails. DOUBLE to REAL applies the same finite overflow and nonzero
  underflow checks; exact numeric to float rounds to the represented binary value.
  NUMERIC-to-REAL parses the exact Decimal text directly to Single, without an intermediate
  DOUBLE conversion (PostgreSQL src/backend/utils/adt/numeric.c:4691-4696).
  Float to integer requires a finite whole number in range, without rounding or
  truncation. NaN and either infinity to any integer target fail with CS02002/22003
  (src/backend/utils/adt/float.c:1267-1270). Float to NUMERIC reads its shortest round-trip text (including an
  exponent when present). A declared scale rounds these digits once, as it rounds text;
  without one Decimal must hold every digit. Non-finite values and values Decimal cannot
  represent fail.
- **Character input:** surrounding whitespace is trimmed for numeric, Boolean,
  temporal, interval, UUID and hexadecimal BYTEA input. Exact numeric text uses
  `[+-]?[0-9]+(\.[0-9]+)?`; grouping, exponent notation, empty and invalid text fail.
  Integer and unscaled NUMERIC input must fit Decimal exactly; a declared NUMERIC
  scale rounds the original digits first, as described below. Boolean input is
  case-insensitive TRUE/FALSE. TEXT identity preserves whitespace; CHAR-to-TEXT
  removes trailing ASCII spaces before conversion. JSON text preserves whitespace.
- **Canonical character output:** Boolean is TRUE/FALSE; exact numbers use invariant
  decimal formatting. REAL/DOUBLE use shortest round-trip formatting, including
  NaN, Infinity, -Infinity and -0 (the zero sign is preserved). DATE is yyyy-MM-dd;
  TIME is HH:mm:ss[.f]; TIMESTAMP is yyyy-MM-dd HH:mm:ss[.f]; TIMESTAMPTZ appends
  a +/-HH:mm offset. Fractions retain up to seven significant fractional digits,
  omitting trailing zeros. INTERVAL follows PostgreSQL's postgres style: positive one
  uses `1 day`, other nonzero day counts use `days` (including `-1 days`), followed by a
  signed HH:mm:ss[.f] clock only when nonzero. Zero is `00:00:00`; negative durations
  give both day and clock negative signs. TimeSpan first normalizes mixed-sign fields:
  `2 days -02:03:04` becomes `1 day 21:56:56`. These forms round-trip through
  SqlLiteralText even at the temporal and interval extrema. PostgreSQL's emission rules
  are src/backend/utils/adt/datetime.c:4675-4694,4875-4890.
  UUID is lowercase hyphenated; BYTEA is `\x` followed by lowercase hex digits,
  including `\x` for empty bytes. `||` renders each non-null operand with this
  built-in CAST-to-TEXT formatting, so `TRUE || ''` is TRUE and
  `DATE '2024-01-01' || ''` is 2024-01-01. NULL still propagates.
- **BYTEA input:** accepts `\x` plus an even number of hex digits, or the UTF-8
  bytes of the original backslash-free text, preserving leading/trailing whitespace and
  whitespace-only payloads (PostgreSQL src/backend/utils/adt/bytea.c:230-231).
  Hex input retains its separate rules: surrounding whitespace is trimmed, its digits
  must be contiguous, and `\x` alone produces empty bytes. Invalid hex, an unpaired Unicode surrogate, any
  other backslash form and a binary length overflow fail; bytes never truncate.
- **JSON and JSONB** accept one complete JSON value at maximum depth 128. Comments,
  trailing commas, extra values and malformed JSON fail. JSON retains its original text.
  Casting JSON or text to JSONB applies canonical key ordering, escaping, whitespace and
  numeric spelling. Casting JSONB to JSON or text returns its canonical spelling. See
  [JSONB spelling and structural comparisons](#jsonb-spelling-and-structural-comparisons).
- **NULL:** returns NULL for every supported target, with the target's result
  type metadata even when every row is null or the result has no rows. Invalid
  target names/modifiers are still errors with a NULL operand.
- **Integers:** signed ranges are -128..127, -32768..32767, -2147483648..2147483647,
  and -9223372036854775808..9223372036854775807. Overflow and nonzero fractional
  parts are errors for ordinary numeric/text conversions; JSON numeric casts use the
  rounding rule above. Ordinary casts never truncate, wrap or substitute zero.
- **Decimal:** the implementation uses `System.Decimal` (96-bit coefficient,
  scale 0..28), not arbitrary precision. Bare DECIMAL/NUMERIC has no additional
  bound. `DECIMAL(p)` means scale 0; `DECIMAL(p,s)` requires `1 <= p <= 28` and
  `0 <= s <= p`. The value rounds to s fractional digits, with midpoint ties away
  from zero, then must satisfy `abs(value) < 10^(p-s)` or it fails with `CS02002`
  (22003). Text and the printed digits of a REAL or DOUBLE round directly to the
  target scale before Decimal conversion, avoiding a second rounding caused by
  Decimal's own precision limit. If the rounded text still cannot fit Decimal
  exactly, or unscaled text cannot fit it exactly, conversion fails with the same
  `CS02002` code.
  The result has exactly s digits after the decimal point.
- **Strings:** CHAR/CHARACTER and VARCHAR/TEXT permit an optional length
  n from 1 through 10485760; bare CHAR is CHAR(1), while bare VARCHAR/TEXT have no CAST length limit.
  Length counts Unicode scalar values. Longer results truncate at a character boundary; CHAR pads shorter results. The
  binary aliases permit the same optional length in bytes. Other targets follow the
  shared [type-modifier rules](#type-modifiers-at-declaration-1438); domains take no parameters.
- **Diagnostics and metadata:** a name that is not a built-in type and that the
  engine does not register as a domain fails while planning with `CS02010`.
  Invalid target arguments produce `CS00005`. Recognized but unsupported temporal precision
  produces `CK00001`; malformed CAST syntax produces `CS00003`.
  A pair no registered cast converts is `CS02011` (SQLSTATE 42846). A conversion
  that fails on the value (a `FormatException`, `OverflowException` or
  `InvalidCastException`, the only failures the built-in casts throw, an
  application's alike) throws `DatabaseException` naming CAST and its target, with
  the original as the inner exception, surfaced as a query error over the wire.
  A built-in NUMERIC conversion's representation failure or modifier overflow
  instead carries `CS02002` (22003), after rounding to its declared scale when
  present. A cast that throws anything else, a cancellation the statement did not ask for
  included, fails with `CS05007` (`Cast TEXT AS cents failed: ...`), as a
  function does, and the connection stays usable; a `DatabaseException` it throws
  passes unchanged. A value a domain target's check refuses is the
  `SqlConstraintViolationException` of kind `DOMAIN` a write raises. The AST
  retains full `DatabaseTypeInfo`; in-process result columns expose the base
  `DatabaseType` and conservative nullability. The existing wire/client contract
  exposes the base type, with a matching boxed runtime value. Neither result
  contract exposes precision/scale fields; CHAR result metadata includes its length,
  and the client has no nullability field.

This is a deliberate ISO/IEC 9075 subset: integer conversion requires an exact
value, declared numeric scale rounds, explicit character conversion truncates,
and CHAR pads shorter results. CAST executes in DEFAULT. CHECK restricts casts to the array forms described under [Persisting arrays](#persisting-arrays).
CAST values in INSERT/UPDATE are converted before the existing destination-column
storage coercion; nested arithmetic therefore sees the converted numeric value.

## Builtin functions

The tables below include the 42 original scalar names and the seven scalar regular-expression functions. See also [full-text search](#full-text-search), [arrays](#one-dimensional-arrays)
and [JSON constructors](#json-constructors-and-aggregates). The full executable
surface includes aggregates and window functions. COALESCE, GREATEST, LEAST, NULLIF, CASE, CAST and EXTRACT are
evaluator special forms, outside the catalog calling convention (owner decision 66).
SUBSTRING, TRIM and POSITION grammar normalizes to calls; directional TRIM becomes
LTRIM or RTRIM. Applications and built-ins use the same reflection-free catalog.
Arity and argument-type errors report CS01006 while planning, including empty
inputs. The message names the accepted signatures.

UPPER, LOWER, LENGTH, CHAR_LENGTH and CHARACTER_LENGTH take one TEXT argument.
POSITION and STRPOS apply the same conversions to both TEXT arguments.
VARCHAR supplies text directly. Enum labels and the text representations of
TSVECTOR and TSQUERY also qualify. LENGTH has no binary or lexeme-count overload.
ABS has a separate signature for each numeric type and returns that same type.
An untyped NULL or NULL parameter selects DOUBLE. For `ABS(NULLIF(NULL, 1))`,
the comparison in NULLIF supplies INTEGER. Signed integer literals select
INTEGER when they fit. A numeric expression already typed BIGINT keeps
that width. Quoted literals and text parameters require an explicit numeric cast,
as for ROUND. These rules also apply in groups, views, CHECKs, generated columns
and partial-index predicates. Index keys must be columns.

In this table, `text` includes CHAR (trailing ASCII spaces are removed when converting
CHAR to TEXT), `integer` includes all signed widths, and `numeric` includes every
integer width, REAL, DOUBLE PRECISION and DECIMAL. Strict means NULL if any argument
is NULL. I means IMMUTABLE, S means STABLE, V means VOLATILE. Integer numeric
results widen to BIGINT unless a row explicitly says otherwise; DECIMAL and
approximate inputs otherwise keep their type. Text searches and character sets
use ordinal Unicode scalar matching.

| Function and signature | Result | NULL rule | Volatility | Origin / deviations |
| --- | --- | --- | --- | --- |
| COALESCE(value [, value ...]) | Common alternative type | First non-NULL; lazy | I | ISO / PG; permits one operand |
| GREATEST(value [, value ...]) | Common argument type | Largest non-NULL argument, NULL if none | I | PG |
| LEAST(value [, value ...]) | Common argument type | Smallest non-NULL argument, NULL if none | I | PG |
| NULLIF(a, b) | Type of a | NULL if equal; otherwise a | I | ISO / PG |
| UPPER(text) | TEXT | Strict | I | ISO / PG; invariant case conversion |
| LOWER(text) | TEXT | Strict | I | ISO / PG; invariant case conversion |
| LENGTH(text) | INTEGER | Strict | I | Counts Unicode scalars |
| CHAR_LENGTH(text) | INTEGER | Strict | I | ISO / PG, counts Unicode scalars |
| CHARACTER_LENGTH(text) | INTEGER | Strict | I | ISO / PG, counts Unicode scalars |
| TRIM(text [, chars]); TRIM([LEADING/TRAILING/BOTH] [chars] FROM text) | TEXT | Strict | I | ISO / PG; default ASCII space |
| LTRIM(text [, chars]) | TEXT | Strict | I | PG; default ASCII space |
| RTRIM(text [, chars]) | TEXT | Strict | I | PG; default ASCII space |
| SUBSTRING(text FROM integer [FOR integer]); SUBSTRING(text, integer [, integer]) | TEXT | Strict | I | ISO / PG; one-based, negative length fails; regex form excluded |
| REGEXP_LIKE(text, pattern [, flags]) | BOOLEAN | Strict | I | Substring match |
| REGEXP_MATCH(text, pattern [, flags]) | TEXT[] | Strict | I | First match or its captures, NULL when absent |
| REGEXP_SPLIT_TO_ARRAY(text, pattern [, flags]) | TEXT[] | Strict | I | Fields between separators |
| REGEXP_REPLACE(text, pattern, replacement [, flags]) or REGEXP_REPLACE(text, pattern, replacement, start [, N [, flags]]) | TEXT | Strict | I | First, Nth or all occurrences |
| REGEXP_COUNT(text, pattern [, start [, flags]]) | INTEGER | Strict | I | Non-overlapping matches |
| REGEXP_INSTR(text, pattern [, start [, N [, endoption [, flags [, subexpr]]]]]) | INTEGER | Strict | I | One-based scalar position, zero when absent |
| REGEXP_SUBSTR(text, pattern [, start [, N [, flags [, subexpr]]]]) | TEXT | Strict | I | Whole match or group, NULL when absent |
| REPLACE(text, from_text, to_text) | TEXT | Strict | I | PG; empty search leaves input unchanged |
| CONCAT(value [, value ...]) | TEXT | Skip NULLs; all NULLs gives empty text | I | PG; uses the existing CAST-to-TEXT formatter, including BOOLEAN TRUE/FALSE |
| CONCAT_WS(separator, value [, value ...]) | TEXT | NULL separator gives NULL; skip other NULLs | I | PG; uses the existing CAST-to-TEXT formatter, including BOOLEAN TRUE/FALSE |
| POSITION(sub IN text) | INTEGER | Strict | I | ISO / PG, one-based scalar position or zero when absent |
| STRPOS(text, sub) | INTEGER | Strict | I | PG, POSITION with reversed arguments |
| LEFT(text, integer) | TEXT | Strict | I | PG; negative count omits trailing scalars |
| RIGHT(text, integer) | TEXT | Strict | I | PG; negative count omits leading scalars |
| LPAD(text, integer [, fill]) | TEXT | Strict | I | PG; nonpositive length gives empty text; default space |
| RPAD(text, integer [, fill]) | TEXT | Strict | I | PG; nonpositive length gives empty text; default space |
| REVERSE(text) | TEXT | Strict | I | PG; reverses Unicode scalars |
| ABS(TINYINT), ABS(SMALLINT), ABS(INTEGER), ABS(BIGINT), ABS(REAL), ABS(DOUBLE), ABS(NUMERIC) | Input type | Strict | I | A signed integer minimum raises CS02002 |
| ROUND(numeric); ROUND(exact_numeric, integer_scale) | Numeric result | Strict | I | ISO / PG; exact halves away from zero, approximate halves to even; a nonnegative integer_scale is the number of digits after the decimal point, at most 28; negative exact scale decides once from the exact discarded remainder, without division rounding (#1661) |
| FLOOR(numeric) | Numeric result | Strict | I | ISO / PG |
| CEILING(numeric) | Numeric result | Strict | I | ISO / PG |
| CEIL(numeric) | Numeric result | Strict | I | PG alias of CEILING |
| POWER(numeric, numeric) | DECIMAL for exact base/integer exponent; base approximate type for integer exponent; otherwise DOUBLE PRECISION | Strict | I | ISO / PG; deviation for owner approval: result type follows operand types, with fractional-typed exponents returning DOUBLE PRECISION even when their value is integral |
| SQRT(numeric) | DOUBLE PRECISION | Strict | I | ISO / PG; PG numeric-result deviation |
| MOD(numeric, numeric) | BIGINT for integers; DECIMAL for exact decimal; DOUBLE PRECISION for approximate | Strict | I | ISO / PG; zero divisor fails |
| SIGN(numeric) | BIGINT for every numeric input | Strict | I | PG; deviation: PG preserves NUMERIC or DOUBLE PRECISION |
| EXP(numeric) | DOUBLE PRECISION | Strict | I | ISO / PG; PG numeric-result deviation |
| LN(numeric) | DOUBLE PRECISION | Strict | I | ISO / PG; PG numeric-result deviation |
| LOG10(numeric) | DOUBLE PRECISION | Strict | I | PG; PG numeric-result deviation |
| CURRENT_DATE | DATE | Never NULL | S | ISO / PG; UTC transaction date |
| CURRENT_TIME | TIME | Never NULL | S | ISO / PG; UTC; TIME WITH TIME ZONE is unavailable |
| CURRENT_TIMESTAMP | TIMESTAMPTZ at +00:00 | Never NULL | S | ISO / PG; transaction start |
| LOCALTIME | TIME | Never NULL | S | ISO / PG; UTC transaction wall clock |
| LOCALTIMESTAMP | TIMESTAMP | Never NULL | S | ISO / PG; UTC wall clock, Kind Unspecified |
| NOW() | TIMESTAMPTZ at +00:00 | Never NULL | S | PG; CURRENT_TIMESTAMP alias |
| EXTRACT(field FROM temporal) | DECIMAL | Strict | I | ISO / PG; fields below |
| DATE_TRUNC(field_text, temporal) | Input temporal type | Strict | I | PG; DATE stays DATE, a PG deviation |
| GEN_RANDOM_UUID() | UUID version 4, per call | Never NULL | V | PG |

For an exact value and negative scale, ROUND compares the exact discarded remainder with
half the scale's power of ten, then rounds once, with ties away from zero. Thus
`ROUND(4.9999999999999999999999999999, -1)` is 0, while `ROUND(5.0, -1)` is 10
and `ROUND(-5.0, -1)` is -10. The rule applies at every supported negative scale,
including -28; division must not first round a value onto a midpoint (#1661).
Reference: PostgreSQL `src/backend/utils/adt/numeric.c:11683-11756`, `round_var`.

EXTRACT fields are YEAR, QUARTER, MONTH, WEEK (ISO week number), DAY, DOW
(Sunday zero), DOY, HOUR, MINUTE, SECOND (with fractional seconds) and EPOCH.
DATE admits only calendar fields and EPOCH; TIME admits hour/minute/second/epoch;
day-time INTERVAL additionally admits day. Field names are case-insensitive; unknown or
incompatible constant fields fail planning for every temporal type. INTERVAL extraction
uses the normalized TimeSpan components: `INTERVAL '36' HOUR` has DAY 1 and HOUR 12.
This departs from PostgreSQL's separate day/time components (DAY 0, HOUR 36).
EPOCH always returns the full duration in seconds.
DATE_TRUNC accepts year/quarter/month/week/day/hour/minute/second/millisecond/
microsecond; TIME and INTERVAL admit day and finer units. Invalid field values
fail with CS01006. There is no session time zone. Standalone DATE_TRUNC('day',NULL)
returns NULL here; PostgreSQL refuses the ambiguous call with 42725. Its Null result,
including with a NULL-valued parameter, stays unknown in CASE and COALESCE.

The five bare CURRENT_*/LOCAL* forms require no parentheses: empty parentheses
report CS00003. A precision argument on CURRENT_TIME, CURRENT_TIMESTAMP,
LOCALTIME or LOCALTIMESTAMP reports CK00001 naming the precision argument,
including in DEFAULT grammar. NOW is written NOW(). Missing separators, unknown
EXTRACT fields and missing closing parentheses report CS00003.

All six clock forms read the instant captured at transaction start: BEGIN or
BeginTransactionAsync for explicit transactions, statement start for auto-commit.
Planning a seek and evaluating every row, child query and later statement in the
transaction use the same instant. COMMIT/ROLLBACK ends that lifetime. The engine's
join pushdown uses this same capture: NOW(), CURRENT_TIMESTAMP and the other four
clock forms are statement-stable, so a plan-time seek bound agrees with its run-time
input filter even if the wall clock advances. Its existing internal TimeProvider
seam remains internal (owner decision 42); DEFAULT
expression defaults use this carrier for omitted columns, explicit DEFAULT and referential SET DEFAULT (#1121). Stable ADD COLUMN defaults freeze the ALTER instant for missing fields; volatile defaults require an empty table.

Numeric domain errors, nonfinite finite-input results, negative SUBSTRING lengths,
numeric overflow and temporal range overflow use CS02002; MOD by zero uses
CS02001. String-producing scalars limit results and Unicode work buffers to 1,048,576
UTF-16 code units (2 MiB of character data). LPAD/RPAD conservatively budget two
UTF-16 units per requested Unicode scalar; REPLACE checks its expanded length and
CONCAT/CONCAT_WS check binary-to-hex expansion and joined length before allocation.
UPPER/LOWER use the same cap; LENGTH/CHAR_LENGTH count without allocating a rune buffer. Oversized requests raise
CS02002 (requested length too large); long loops observe statement cancellation. CHECK accepts only immutable functions, so clocks and random UUIDs are
refused before mutation. Volatile calls never become seek bounds.

Every scalar position uses these rules, including JOIN ON, grouping/HAVING,
ordering and INSERT/UPDATE expressions. LENGTH, CHAR_LENGTH, CHARACTER_LENGTH,
SUBSTRING, LEFT, RIGHT, LPAD, RPAD, REVERSE, POSITION and STRPOS count Unicode
scalar values and never split a surrogate pair. CAST/VARCHAR(n) bounds use the
same character unit.

Built-in names reserved at every arity include UPPER, LOWER, LENGTH, ABS,
TRIM, LTRIM, RTRIM, SUBSTRING, REPLACE, CONCAT, CONCAT_WS, POSITION, STRPOS,
LEFT, RIGHT, LPAD, RPAD, REVERSE, CHAR_LENGTH, CHARACTER_LENGTH, ROUND, FLOOR,
CEILING, CEIL, POWER, SQRT, MOD, SIGN, EXP, LN, LOG10, CURRENT_DATE, CURRENT_TIME,
CURRENT_TIMESTAMP, LOCALTIME, LOCALTIMESTAMP, NOW, DATE_TRUNC, GEN_RANDOM_UUID.
NULLIF and EXTRACT are reserved special forms. Function words bind as ordinary
identifiers without a call. Unquoted niladic names read their values and need
quoting to name a column.
Existing join-keyword restrictions on LEFT/RIGHT aliases remain. Canonical expression rendering quotes BOTH/LEADING/TRAILING when used as identifiers, preserving TRIM round trips. Applying an
existing compiled schema with newly quoted function-named columns is a no-op.

SUM and AVG each expose NUMERIC, REAL and DOUBLE overloads in `COHESION_SCHEMA.FUNCTIONS`.
Signed integers and untyped NULL select NUMERIC. MIN and MAX accept one value.
COUNT accepts a value or `*`.
ROWS, RANGE offsets, GROUPS, EXCLUDE, aggregate windows and value-window functions execute as described under Window stage.
Ranking and LAG/LEAD require OVER and execute as described under Window stage. LOG(base, x), trig,
the array and set regular-expression functions, TO_CHAR and other unknown names remain CS01016.

PostgreSQL implementation references (local reference clone):
`src/backend/parser/gram.y:16249-16371,17203` (special grammar),
`src/backend/utils/adt/varlena.c:586-678,916-940,4695,4735` (scalar string semantics),
and `src/backend/utils/adt/timestamp.c:1619-1621,1677,1691` (transaction clocks).
No reference implementation code is copied.

**Registered functions.** An application function has a name (an identifier), parameter
types, a result type, a volatility and a NULL rule. A name and parameter-type list is
registered once, and a name is either scalar or aggregate. Application registration
rejects the reserved built-in names above at every arity with `ArgumentException`.
An overload cannot overlap the arity of another built-in. A name that is
a window operator name (`RANK`, `LEAD`, ...), a frame/value modifier in its grammar
position, a type name (`INT`, `DATE`), `ANY`, `SOME`, `LOCALTIME` or `LOCALTIMESTAMP`
cannot be registered. An argument converts to its
parameter's type along INT8 → INT16 → INT32 → INT64 → NUMERIC → DOUBLE, or REAL → DOUBLE;
nothing converts from text, so a DATE or UUID parameter takes a column or a parameter of
its type, not a string literal. Inside a grouping, a grouping key or an aggregate result
has its type for that choice (`describe(COUNT(*))` calls `describe(BIGINT)`). A strict
function (the default) returns NULL over a NULL argument without being called, and a strict
aggregate skips the row. An `IMMUTABLE` call whose arguments are constants or parameters is
computed once, while the statement is planned. Immutable constant calls in shared SQL function/domain
bodies, table CHECKs and DEFAULT expressions can also fold when the definition is bound, using that
operation's cancellation token. Remaining calls use the evaluating statement's token. A `CHECK` admits only `IMMUTABLE` functions,
so a function registered with the default `VOLATILE` volatility is refused there, naming its
volatility; one returning BOOLEAN is a predicate by itself, and DDL refuses a CHECK that
compares an application function's result with a value of a type it does not compare with,
or uses one that is not a number in arithmetic. What a function throws fails the statement
as `CS05007`, which names it, and so does a result of another type than the function
declares (a type that widens to the declared one is converted); the statement writes
nothing and an explicit transaction stays usable, as for every coded failure. A sign over a
constant is itself a constant, so `ABS(-5)` is computed once too. An application function's
`OperationCanceledException` is also `CS05007` unless the statement's own token is
canceled, regardless of the exception's token. This applies to every aggregate phase and
to engine/SQL domain checks and application calls inside SQL functions, including LIMIT/OFFSET,
seek-bound evaluation and constant folding during planning. Actual cancellation stops folding
immediately; it is never deferred and retried as a function failure. The coded error
leaves the wire connection usable; actual statement cancellation retains its cancellation behavior.

A statement waiting for another statement to bind the same shared function body, collation variant
or table definition can cancel its own wait. It does not cancel the computing statement. Different
entries and unrelated metadata queries proceed independently. Canceled or failed binding attempts
are not cached; a subsequent caller retries using its own token. Definition DDL remains committed
if its following body preparation fails, and later statements prepare only the entries they need.

**Stored calls.** Each call binds to its recorded signature. Another overload
cannot take its place. See [Persisted definitions are canonical](#persisted-definitions-are-canonical)
for the effect of an unavailable signature, weaker volatility or an incompatible result.

A call absent from the engine catalog, table function registry and profile's executable
and recognized-unsupported lists fails at plan time with `CS01016`, `Unknown function '<name>'.`
before any row is read (#1068). Deferred frame and value-modifier forms fail at parse time
with a named CK00001, even over an empty table. Ranking, navigation and value calls
require OVER and bind as described in Window stage.

The ISO datetime value functions execute as described in the T1 table above.
Their unqualified, unquoted spellings never bind a column; quote an identifier
to read a same-named column. Schema rendering quotes both executable function
names and recognized-unsupported vocabulary. Existing compiled schemas reapply
without a migration solely because an identifier now needs delimiters.
`SqlLanguageConformanceTests` is the single function-coverage guard: every declared
function needs a passing live case, and a case for a retired name fails too. Adding a function to a registry also requires a live case
and an update to any existing refusal test for that spelling.

## Diagnostics

| Code | Severity | Meaning |
|---|---|---|
| `CK00001` | Error | Recognized clause, keyword, function, operator or type modifier is not supported by the SQL model surface, including PostgreSQL’s symbolic LIKE aliases, temporal precision and INTERVAL field qualifiers in declarations and CAST (#1438); the message names the construct and, for a modifier, its declaration |
| `CS00001` | Error | Empty query text |
| `CS00002` | Error | Unknown command (recognized unsupported clauses use `CK00001`) |
| `CS00003` | Error | Malformed syntax: text after a complete statement or after its terminating `;`; a missing expression, closing token, keyword, name or `VALUES` row; an unterminated string, quoted identifier or block comment; a character outside the dialect, such as `?` or a non-ASCII digit, which binds no alias or column (#1101); a numeric literal whose exponent has no digits; an incomplete or malformed IS predicate; `NOT` after an operand without a recognized predicate; an incomplete LIKE ESCAPE; mixed or duplicate pagination clauses, incomplete FETCH, or malformed TOP; an incomplete `IF [NOT] EXISTS`; `ALTER` without `TABLE`; an unknown or incomplete `ALTER TABLE` action; and missing set operands or an unparenthesized operand window before a set operator; malformed transaction-control, JOIN, GROUP BY, HAVING, CAST, COLLATE, or constraint/DDL syntax |
| `CS00005` | Error | Invalid type modifiers at any declaration or CAST: malformed arguments (including CHAR(MAX)), out-of-range length/precision/scale (including FLOAT outside 1..53 bits), arguments a type does not take, or a rejected type spelling (BIT, SMALLDATETIME, TIME WITH TIME ZONE); names the declaration and reason. Temporal precision and INTERVAL qualifiers use CK00001 |
| `CS00006` | Error | Expression nesting exceeds the limit (256 levels by default, configurable within 32..4096), or parentheses nest deeper than the limit; an `AND`/`OR` chain counts one level. The rest of the statement is not parsed. An engine also reports it for a typed request whose statement nests deeper than the engine's limit (#1151) |
| `CS00007` | Error | The statement is within the nesting limit, but the thread parsing it has too little stack left to recurse that deep; the same text parses on a thread with more stack. An engine parsing statement text reports this as `CS05004` (#1151) |
| `CS00008` | Error | Invalid DATE, TIME, TIMESTAMP, TIMESTAMPTZ, day-time INTERVAL or X binary literal content; the span covers the complete literal. Recognized unsupported forms use CK00001 |
| `CS00009` | Information | Statement does not end with `;` |
| `CS00012` | Error | Malformed or incomplete transaction isolation mode (42601) |
| `CS02001` | Error | Division by zero during evaluation (ISO SQLSTATE 22012) |
| `CS02002` | Error | Numeric value out of range during evaluation, store assignment, DEFAULT conversion or built-in NUMERIC CAST, including an inexact Decimal representation after any declared-scale rounding (ISO SQLSTATE 22003) |
| `CS02003` | Error | Datatype mismatch, including non-numeric signs, non-Boolean search conditions (WHERE, JOIN ON, HAVING, ON CONFLICT DO UPDATE WHERE, searched CASE WHEN and AND/OR/NOT operands), non-Boolean IS TRUE/FALSE/UNKNOWN operands, and incompatible set-operation column types; set errors name both types and the one-based position (ISO SQLSTATE 42804) |
| `CS05004` | Error | Statement too complex: parsing it or a walk over it needs more stack than the executing thread has left, which a statement within a high configured nesting limit or a thread created with a small stack can reach (ISO SQLSTATE 54001, #1151) |
| `CS01005` | Error | A column reference is invalid here. This includes an `INSERT ... VALUES` row or a LIMIT/OFFSET/FETCH/TOP count, including a count child referring to its owner or an ancestor (ISO SQLSTATE class 42, #1165), and a generated column in a COPY table list (42P10). Planning refuses the statement. |
| `CS01006` | Error | A function call has no matching overload. Examples include an unsupported argument count (`ABS(1, 2)`, `UPPER()`, `COALESCE()`, `COUNT(a, b)`, `SUM()`), `*` for a function other than a parameterless aggregate such as `COUNT`, or argument types no overload takes (`SUM(name)` over text). Reported while planning any expression, including CHECK and DEFAULT, or evaluating an unplanned call (ISO SQLSTATE class 42, PostgreSQL 42883, undefined function, #1189). |
| `CS05007` | Error | A function threw while the statement ran: anything but a `DatabaseException`, cancellation of the statement itself or an exhausted stack or memory, which is the inner exception; or a `CAST`'s registered cast threw anything but those and a value's fault (`FormatException`, `OverflowException`, `InvalidCastException`), a cancellation the statement did not ask for included (`Cast TEXT AS cents failed: ...`, E3); or a function returned a value of another type than it declares (one that widens to the declared type is converted), or NULL when it declares it never returns NULL. The message names the function (ISO SQLSTATE 38000, external routine exception; E2) |
| `CS01008` | Error | A function call that more than one overload accepts equally well, such as an overloaded function over a NULL literal. Raised while planning; a `CAST` on an argument chooses (ISO SQLSTATE 42725, ambiguous function; E2) |
| `CS01009` | Error | A stored definition needs a function whose recorded signature is unavailable, whose volatility is incompatible, whose body failed to bind or whose registered result no longer fits. Reported on use or during declared-database provisioning (SQLSTATE 42883, `undefined_function`). |
| `CS02010` | Error | A type name that is neither a built-in type nor a domain in the merged engine/SQL type environment: a column type in DDL or a `CAST` target, raised while planning; or a write that assigns a stored column whose domain the opening engine cannot resolve, or resolves over another storage type, length, precision or scale than the column stores. The database opens and its reads, and writes that do not assign the column, proceed; an engine build that declares the database fails with it (ISO SQLSTATE 42704, undefined object, PostgreSQL's "type ... does not exist"; E3, decision 65's rule applied to domains). The one code names both causes, an unknown name while planning and a stored column's unregistered domain, where E2 split a function's two (`CS01006`, `CS01009`); whether to split it is an open owner question |
| `CS02011` | Error | A `CAST` whose operand's type no registered cast converts to the target, nor is of its storage type: raised while planning when the plan knows the operand's type, the same over an empty table as over a populated one, and while evaluating for a parameter, whose type only its value reveals (ISO SQLSTATE 42846, cannot coerce, PostgreSQL's "cannot cast type ... to ..."; E3) |
| `CS02012` | Error | Character value exceeds its destination's declared length and the excess is not entirely ASCII spaces: INSERT, INSERT ... SELECT, UPDATE, DEFAULT or ADD COLUMN backfill, for plain columns and domain base types. Explicit CAST truncates instead (ISO SQLSTATE 22001, string data right truncation; #1418) |
| `CS05013` | Error | Invalid statement, expression, DDL or query shape for the executor |
| `CS01014` | Error | Table does not exist |
| `CS01015` | Error | Unknown or ambiguous column |
| `CS01016` | Error | Unknown function, absent from executable and recognized-unsupported vocabulary (SQLSTATE 42883, undefined_function) |
| `CS05017` | Error | Invalid aggregate placement or grouping expression |
| `CS01075` | Error | Subquery in a CHECK constraint (permanent refusal, SQLSTATE 0A000) |
| `CS01076` | Error | Subquery in a DEFAULT expression, including a table read through a SQL function (permanent refusal, SQLSTATE 0A000) |
| `CS01077` | Error | SELECT INTO in a COPY source (permanent refusal, SQLSTATE 0A000) |
| `CS01078` | Error | Utility command in a COPY source (permanent refusal, SQLSTATE 0A000) |
| `CS01079` to `CS01092` | Error | Disallowed [SELECT locking clauses](#select-locking-clauses), query shapes and targets |
| `CS01093` | Error | A record definition list is required, forbidden, duplicated or incompatible with the function result. |
| `CS01094` | Error | A set-returning function was called outside a FROM source. |
| `CS01095` | Error | No unique supported table function signature matches the supplied arguments. |
| `CS01111` | Error | A stored definition parses but fails to bind or convert a literal for a reason other than an unresolved function. Reported on use or during declared-database provisioning (SQLSTATE 42P17, `invalid_object_definition`). |
| `CS02018` | Error | Invalid ordering ordinal, row count or CAST target declaration |
| `CS01019` | Error | Duplicate target column, key constraint column, PRIMARY KEY declaration, table binding or ambiguous output name |
| `CS01020` | Error | No value supplied for a parameter; rejected before rows are read or written |
| `CS01023` | Error | Caller parameter keys collide after one leading sigil is stripped |
| `CS03027` | Error | ADD COLUMN with a volatile DEFAULT on a table with live rows requires a rewrite; names the column (#1121, #1447) |
| `CS01028` | Error | SQL namespace does not exist for schema/table/index DDL (PostgreSQL SQLSTATE 3F000); DROP TABLE IF EXISTS remains a no-op |
| `CS03029` | Error | CREATE SCHEMA names an existing namespace without IF NOT EXISTS (PostgreSQL SQLSTATE 42P06) |
| `CS03030` | Error | DROP SCHEMA RESTRICT finds dependent objects; the message offers CASCADE (PostgreSQL SQLSTATE 2BP01) |
| `CS03031` | Error | DROP SCHEMA targets dbo, which code-first provisioning requires |
| `CS05032` | Error | DISTINCT/ALL/input ORDER BY on a scalar function, or DISTINCT input ordering whose keys are absent from the arguments (PostgreSQL 42809 / 42P10) |
| `CS03033` | Error | Invalid persisted view declaration/replacement, changed recorded column identity, oversized view record, or otherwise uncoded stored-body binding failure |
| `CS06041` | Error | Storage/index operation failed (I/O SQLSTATE 58030); ExecutionFailure preserves the connection and aborts an explicit transaction (#1364) |
| `CS05042` | Error | An encoded row, index key, included-column payload or catalog definition exceeds its size limit, or catalog DDL generation is exhausted (SQLSTATE 54000, program_limit_exceeded); the statement writes nothing and an explicit transaction remains active (#1266, #1653) |
| `CS05043` | Error | Server-side statement timeout (SQLSTATE 57014, query_canceled); failed statement changes and new lock resources are rolled back/released, and the session and explicit transaction remain usable (#1231) |
| `CK04014` | Error | The statement deadline expired while waiting for a journal checkpoint (SQLSTATE 57014, query_canceled). The statement remains atomic (#1283) |
| `CS05097` | Error | Syntactic or expanded target list exceeds 1,664 entries; names the limit and attempted count (SQLSTATE 54011, too_many_columns; #1792) |
| `CS05114` | Error | Estimated parse memory exceeds the configured [parse memory limit](#parse-memory-limit) |
| `CS04044` | Error | Individual lock-wait timeout, including unique-key waits (SQLSTATE 55P03, lock_not_available); same statement-atomic failure contract as CS05043 (#1231) |
| `CS04077` | Error | NOWAIT could not acquire a requested lock (SQLSTATE 55P03, lock_not_available) |
| `CS04078` | Error | One SELECT requested more than 10,000 distinct physical row locks |
| `CS05045` | Error | Result encoding/preparation failed. Writing statements and locking reads (including EXPLAIN ANALYZE of a locking SELECT) prepare the header and rows before commit and any result frame. A preparation failure rolls back only the DML statement or locking read. Ordinary SELECT, other EXPLAIN, system views and SHOW encode during delivery and may fail after partial frames, which the client discards. Includes encoding failures or a header/row above ProtocolFrameHeader.MaxPayloadLength (currently 16 MiB). The protocol imposes no aggregate result cap. Size refusals map to SQLSTATE 54000 and report encoded size and frame limit. The connection and explicit transaction remain usable on result failures. Transport failures are terminal (#1651). |
| `CS02034` | Error | A LIKE, ILIKE or SIMILAR TO escape is neither empty nor one Unicode scalar, or a LIKE/ILIKE pattern ends with the escape character (SQLSTATE 22025); ExecutionFailure leaves the connection usable |
| `CS02085` | Error | A regular-expression pattern is malformed or contains an unsupported construct. |
| `CS02086` | Error | A pattern exceeds a syntax, repetition, class or automaton limit. |
| `CS02087` | Error | A regular-expression operand or SIMILAR TO escape has a non-text type. |
| `CS02088` | Error | The effective collation of the match is nondeterministic. |
| `CS02089` | Error | Unknown function flag, unsupported final regex syntax mode, or global matching requested outside REGEXP_REPLACE or REGEXP_MATCHES. |
| `CS02090` | Error | A regex function's start, occurrence, endoption or subexpression number is outside its allowed range. |
| `CS02091` | Error | The step of `generate_series` is zero. |
| `CS02092` | Error | The series exceeds the supported value range. |
| `CS05099` | Error | One match exceeds 1,000,000 work units. |
| `CS03035` | Error | ON CONFLICT has no matching unique arbiter, a named target is not a unique index, or DO UPDATE omitted its target (PostgreSQL 42P10) |
| `CS05036` | Error | ON CONFLICT DO UPDATE or MERGE cannot affect a row a second time (PostgreSQL 21000) |
| `CS05085` | Error | Conflicting replacement of one column through referential actions (27000) |
| `CS03037` | Error | UNIQUE, PRIMARY KEY or unique-index violation, including a second unique index during ON CONFLICT DO UPDATE (SQLSTATE 23505, unique_violation) |
| `CS03038` | Error | Table CHECK or domain-check violation, including writes, CAST to a domain and function domain arguments/results (SQLSTATE 23514, check_violation) |
| `CS03098` | Error | A second clustered index conflicts with the named main tree. |
| `CS03099` | Error | DROP_EXISTING would change the definition of the named primary key. |
| `CS03100` | Error | Replacing a clustered index requires CLUSTERED or NONCLUSTERED. |
| `CS03039` | Error | FOREIGN KEY violation: missing parent on INSERT/UPDATE, or referenced key protected by RESTRICT/NO ACTION on DELETE/UPDATE, including deferred checks at SET CONSTRAINTS IMMEDIATE or COMMIT (SQLSTATE 23503, foreign_key_violation) |

Each SqlConstraintViolationException carries exactly one Error diagnostic. Its message names
the constraint and table (no table for a domain CAST), without raw unique keys or unrelated
row values. The enclosing statement span is attached when available. SQLSTATE mappings
follow PostgreSQL `src/backend/utils/errcodes.txt:237-240`; SQLSTATE is not a separate field
in the diagnostic carrier. NOT NULL remains CS03024 (23502). The live constraint corpus
in SqlLanguageConformanceTests and both-transport SqlConstraintDiagnosticWireTests pin the
codes, locations, statement rollback and continued use of the session/transaction.

**Row and index-key limits (#1266, #2156).** A row can be longer than a page. When its encoded form,
including the MVCC header, passes 8,092 bytes, its largest TEXT, VARCHAR, CHAR, JSON, JSONB, BYTEA,
array, GEOMETRY and GEOGRAPHY values are stored outside it and the row keeps 36 bytes for each.
One value is limited by StatementMemoryBudget: three times its encoded length must fit in the
budget, to store it and to read it, about 21 MB of value at the default of 64 MB. The same holds for
all values of one result row together and for all values that one INSERT, UPDATE or MERGE stores
(CS05067). A SELECT whose result does not fit in memory needs five times the length of one row, for
the temporary file, and DISTINCT and GROUP BY on the value itself need seven and ten times. A
network client also needs each result row to fit in one 16 MiB frame (CS05045). What is left of the
row must fit in 8,092 bytes (CS05042); a table's own definition record keeps the number of columns
below that.
INSERT VALUES, INSERT SELECT, UPDATE, ON CONFLICT DO UPDATE and referential SET NULL/SET DEFAULT
check final replacement records before physical apply. Encoded index keys, including collation
transforms and component delimiters, are limited to 1,024 bytes for both unique and nonunique
indexes; index construction uses the same check. Equality with either limit is accepted.
ON CONFLICT checks sizes only for rows and keys it writes: DO NOTHING may discard an oversized
proposal, and DO UPDATE may replace it with a fitting row even if the proposal's row or a
non-arbiter UNIQUE key exceeds its limit. Lock hashes, arbiter lookups and old-value tombstones
do not enforce write-size limits. This follows PostgreSQL's arbitration before insertion
(`src/backend/executor/nodeModifyTable.c:1121-1232`).
Server-side execution limits (#1231) are configured through SQL engine options and nullable
session-object overrides, not SQL SET statements. StatementTimeout and LockTimeout default to
zero (off); a null session override inherits its engine default. A statement timer is cooperative
and begins after parsing; each contended lock wait gets its own lock-timeout budget. Timers may
stop execution, never a started commit or mandatory cleanup after a DDL self-commit. SQL keeps
its statement-atomic transaction contract after either timeout; grants from earlier statements
and upgrades of already-held resources remain until transaction end. Caller cancellation keeps
its cancellation meaning. The cause that ends a lock wait determines its diagnostic even if a
later statement deadline expires before its continuation runs. Provisioning schema sessions set
both timeouts to zero; their caller/lifecycle cancellation still applies, including to deferred
index builds. CREATE/DROP FUNCTION and DOMAIN finish binding after self-commit without observing
cancellation again. SqlTimeoutConformanceTests and SqlTimeoutRegressionTests are the executable conformance corpus for
these engine-visible limits; no grammar/profile clause count changes.

Catalog mutations, index-owner reservations, roots and copy chunks all wait for a pending
journal checkpoint. LockTimeout applies only to lock waits. If StatementTimeout expires
during checkpoint admission, SQL reports CK04014 / SQLSTATE 57014. The failed statement
releases its work and new grants. Caller cancellation remains cancellation. An explicit
transaction and TCP session remain usable (JournalAdmissionPauseTests and
SqlJournalAdmissionWireTests, #1283).

Self-committing statements check catalog admission before taking locks. A pause that starts
later can leave the statement holding model grants, a snapshot pin, the DDL definition lease
and a script's apply lease. It holds neither the apply gate nor catalog locks while waiting.
Completed chunks stay in place. Reads retain ordinary snapshot and locking behavior.
Paused engines report Degraded health with CK06006. A pending pause alone leaves the database online.

A refusal carries CS05042 / SQLSTATE 54000, naming the table, actual byte size and limit.
The failure leaves the session usable and an explicit transaction active, with earlier statements
intact. Failed upsert preparation releases its new key and row grants, including a row retained
after waiting, while preserving earlier transaction locks. SQLSTATE is a documented mapping,
not a new wire field. PostgreSQL's early oversized-tuple refusal is in
`src/backend/access/heap/hio.c:527-534`. `SqlProgramLimitConformanceTests` exercises both execution
boundaries and exact limits; `SqlUpsertArbitrationConformanceTests` exercises release after a wait.

Positions are absolute character offsets into the statement text; line/column
presentation is computed by tooling from the source (offset → line mapping), not
carried per node.

**Keyword disposition (#1101).** Every keyword of the profile, and every entry of
the internal recognized-unsupported table (`SqlUnsupportedVocabulary`), either
parses inside a supported clause or reports exactly one `CK00001` naming its
construct. The table identifies clause keywords for the preflight scan.
UNION, INTERSECT and EXCEPT remain profile keywords and execute; CORRESPONDING is rejected contextually after an operator and optional quantifier, without reserving that identifier. It also holds every other word or
operator outside the profile's keywords that a dedicated rule recognizes and
rejects with `CK00001`: `[NOT] MATERIALIZED`, `SEARCH`/`CYCLE`,
SELECT-tail `FOR NO KEY UPDATE` / `FOR KEY SHARE`,
`CREATE COLLATION`, `CREATE FULLTEXT`, and
`WITHIN GROUP` after a non-LISTAGG call, LISTAGG ON OVERFLOW (contextual),
plus `PERCENT` and `WITH TIES` after
FETCH or TOP. The sequence words `SEQUENCE`, `MINVALUE`, `MAXVALUE`, `CYCLE`, `CACHE` and
`RESTART` are profile keywords since sequence DDL executes (#1717); only the recursive-CTE
`SEARCH`/`CYCLE` clause is still rejected. Identifiers spelled like these recognized-unsupported words,
including `MATERIALIZED`, `SEARCH`, `percent` and `ties`,
render quoted in canonical SQL. `WITH` remains a profile keyword; its nested-form
refusal is a dedicated parser rule. RECURSIVE is a profile keyword, rejected with
`CK00001` only before MERGE. Executable GROUPS/EXCLUDE and IGNORE/RESPECT NULLS use contextual parser rules;
executable window and datetime names live in the profile. Profile keywords
that start an unsupported form by another rule, such as `LEFT` or `CROSS`, need no entry.
A recognized construct is skipped once it is reported, so the text after it adds
no second diagnostic. For example, the refused `WITHIN GROUP` clause is
consumed in full. `SqlKeywordDispositionTests` (Sql.Language)
holds one case per word. It fails when a keyword or table entry is added without
one, so the item that adds a word adds its case in the same change. It also fails
when an entry's diagnostic does not name the construct the table records for it.

Every planner rejection carries structured `DatabaseException.Diagnostics`: a stable code,
severity, message and the offending AST location where available. The in-process message
contains no code prefix. SQL sends Diagnostics before Error for execution failures.
Text factories and sessions throw `DatabaseParseException` containing every statement
diagnostic, ordered by start offset. A parsed typed request with errors throws the same
exception with the same complete list; no recovery AST executes. Error carries the first error’s detail.
While planning, the engine raises `CS02003` for a sign over an operand it knows
is not a number, `CS01005` for a column reference where no columns are in
scope, `CS01006` for a function call whose arguments no overload of its function
accepts, and `CS01008` for one several accept equally well. The executor evaluates row
counts at relation startup, where their arithmetic faults (`CS02001`, `CS02002`) surface.
Any planner walk can report `CS05004`. Comparison-literal coercion for an access path falls back
to residual evaluation if the value fails the destination's declared bounds.

The engine supplies structured diagnostics in process. Planning errors include source
offsets when the syntax tree identifies the offending expression. A runtime failure
without a source location leaves its offsets null. The wire's
`ExecutionFailure` text leads with the code. The arithmetic fault contract above
defines when each of `CS02001`–`CS02003` is raised, the expression
nesting limit when `CS05004` is, the column-scope rule for VALUES and
counts when `CS01005` is, the function-argument and overload rules under Statement
completeness when `CS01006` and `CS01008` are, and the registered-function rules
under Builtin functions when `CS05007` and `CS01009` are, the type and cast rules
under Explicit conversion when `CS02010` and `CS02011` are, and Declared bounds
on writes when `CS02012` is. The engine's transaction-state codes,
`CS04001`–`CS04003`, its offline-database code, `CS04004`, and its aborted-transaction
code, `CS04005`, are documented in the SQL engine design.

## Code-first literal defaults (B2)

The column builder's `Default(value)` renders C# values at compilation. Strings
and characters are quoted with apostrophes doubled, numbers use invariant culture, Boolean
values use `TRUE`/`FALSE`, and null uses `NULL`. Temporal values and GUIDs use invariant quoted
text converted to the column type. Enums use their numeric storage values.
`table.Column("Placed").DateType().DefaultSql("DATE '2026-01-01'")` supplies a
SQL literal directly. Both forms store the resulting literal text in the
`cohesion/database-schema/v14` document, so equal text gives the same hash. This format records CHAR separately from VARCHAR and normalizes
an omitted decimal scale to zero when precision is present. Earlier artifacts, applied markers
and pending targets are refused before hash comparison (SqlSchemaValidationException,
InvalidDocument at schema.format; COHDBSDK206 for SDK migration input). Rebuild artifacts and
recreate databases recording an earlier schema format; there is no upgrade or old-hash reconciliation.

`DEFAULT -7` and `DEFAULT -1.2500` accept a single numeric minus. Arithmetic, nested unary expressions,
functions and other computed expressions remain unsupported in typed defaults. SQL column defaults
admit scalar expressions, including in ADD COLUMN under its nonvolatile fast-default rules (#1121); see E4 below. `DEFAULT NULL` has the same
stored meaning as no default. A binary default is a quoted `\x` prefix followed by even-count
hexadecimal digits, for example `DEFAULT '\x007FFF'`; no whitespace or octal escapes are accepted,
and the column's length bounds still apply. The typed `byte[]` renderer emits uppercase digits.
The ISO `DEFAULT X'007FFF'` spelling also works. Quoted backslash-x defaults keep
resolving after reopen; COLUMN_DEFAULT reports the resolved value as X hex.
General text-to-BYTEA conversion is separately defined by the [CAST contract](#explicit-conversion-cast-1022-e3).

## SQL definitions and declared scripts (E4)

~~~sql
CREATE FUNCTION increment(p INT) RETURNS INT IMMUTABLE STRICT RETURN p + 1;
CREATE OR REPLACE FUNCTION increment(p INT) RETURNS INT LANGUAGE SQL
  IMMUTABLE STRICT BEGIN ATOMIC RETURN p + 2; END;
DROP FUNCTION increment(INT);
CREATE TABLE prices (id INT PRIMARY KEY, amount INT);
CREATE FUNCTION price_for(p INT) RETURNS INT STABLE LANGUAGE SQL STRICT
  RETURN (SELECT amount FROM prices WHERE id = p);
SELECT price_for(1);
DROP FUNCTION price_for(INT);
DROP TABLE prices;
CREATE DOMAIN positive AS INT DEFAULT 1 NOT NULL CONSTRAINT positive_value CHECK (VALUE > 0);
DROP DOMAIN positive;
~~~

**CREATE FUNCTION** accepts named parameters and an optional LANGUAGE SQL clause.
For a scalar return type, the body supplies one expression.
Write `RETURN expression` or `BEGIN ATOMIC RETURN expression; END`. The inner semicolon
is required. Place `LANGUAGE SQL` anywhere among the options after the result type and
before the body. It can precede, follow or separate the volatility and null options.
Omitting it selects SQL. Other languages report `CK00001`. Repeating an option, putting
LANGUAGE after the body or including a second RETURN reports `CS00003`. Procedural and
string bodies, qualified function names and external parameters are outside this grammar.

**Set results** use `RETURNS TABLE(name type, ...)` or `RETURNS SETOF type`. Only
`BEGIN ATOMIC SELECT ...; END` supplies a set. A RETURN, missing inner semicolon or
second statement fails parsing with `CS00003`. A top-level set operation in the
block reports `CK00001`. A scalar `RETURN (SELECT ...)` retains its one-row rules.

~~~sql
CREATE FUNCTION steps(p INT) RETURNS TABLE(n INT)
  LANGUAGE SQL STABLE STRICT BEGIN ATOMIC
    SELECT i FROM generate_series(1, p) AS g(i);
  END;
SELECT * FROM steps(3) WITH ORDINALITY;
CREATE FUNCTION labels() RETURNS SETOF record
  LANGUAGE SQL STABLE BEGIN ATOMIC
    SELECT * FROM (VALUES (1, 'one'), (2, 'two')) AS v;
  END;
SELECT * FROM labels() AS t(id INT, label TEXT);
~~~

CREATE binds the SELECT under the function's parameter scope, checks the result
width and assignment compatibility of TABLE and scalar SETOF results (`CS03301`
on mismatch) and records dependencies as for a scalar query. The declared set
result uses type identities, discarding length, precision and scale except for
domains. A SETOF record call supplies its own descriptor including type modifiers.
The SELECT can return zero or more rows. The calling query includes that SELECT
as a derived query plan. Each invocation evaluates its arguments once. Repeated
uses of a parameter see the same value. STRICT skips the body and returns no
rows if any checked argument is NULL. The body uses the caller's
statement snapshot. A VOLATILE body retains its evaluation order. An IMMUTABLE
set-returning function may use immutable expressions without reading tables, views
or system relations. See [Table functions and VALUES in FROM](#table-functions-and-values-in-from)
for invocation and naming rules.

**Replacement** looks up the normalized name and input storage types. A different storage
signature creates a distinct overload. For an existing signature, OR REPLACE keeps its
identity, input names, parameter types and return type. Changing between scalar and set
results, or changing the names, types or order of TABLE columns, fails with `CS03304`.
This applies even to a single TABLE column. Unquoted input names fold to
lower case. Delimited input names preserve case. Older records kept the written name
without recording whether it was delimited. For a stored input named `P`, use `"P"`
when replacing that function. The body, volatility and null behavior come from the
new declaration, including defaults for omitted options.
Direct and mutual recursion are refused, including cycles introduced by replacement.
Before publication the engine revalidates the affected functions, views, CHECKs, DEFAULTs
and partial index predicates. If a predicate would include or exclude a different set of
live rows, replacement fails with `CS03308`. A failed validation leaves the prior
definitions in effect. An executing statement retains the definitions it started with.
See the PostgreSQL 16 [function grammar](https://github.com/postgres/postgres/blob/c372fbbd8e911f2412b80a8c39d7079366565d67/src/backend/parser/gram.y#L8107-L8121)
and [replacement checks](https://github.com/postgres/postgres/blob/c372fbbd8e911f2412b80a8c39d7079366565d67/src/backend/catalog/pg_proc.c#L375-L497).

An explicit transaction may stage one replacement of an existing SQL function. Queries
in that transaction see the staged body. COMMIT publishes it to other sessions.
ROLLBACK or ROLLBACK TO a savepoint preceding the replacement discards it.
Data changes, SET CONSTRAINTS and other definition changes must run separately
(`CS04003`). Staging takes the database's exclusive definition lease, which the transaction
keeps until it ends, so other sessions' DDL waits for it and cannot change the catalog under
the staged body. A deadlock on the lease reports `CS04065`; retry the replacement in a new
transaction.

**Scalar queries** use `RETURN (SELECT ...)` as the complete body. CREATE binds the
query to its relations and columns and resolves calls to specific overloads. An aggregate
can appear in the query. The ordinary [scalar subquery rules](#subqueries-and-query-source-inserts-1021)
apply. The query supplies one column. Zero rows yield NULL and multiple rows report
`CS02046`. Like a view, the body reads with the invoking statement's access to stored
tables, views and system relations. The statement's snapshot includes earlier writes
in the same transaction and excludes the calling statement's own writes. The query
counts toward both the 32-level subquery limit and the statement expression limit.

**Volatility and nulls** default to VOLATILE and CALLED ON NULL INPUT, including for
query bodies, following the PostgreSQL 16 [declaration defaults](https://github.com/postgres/postgres/blob/c372fbbd8e911f2412b80a8c39d7079366565d67/src/backend/commands/functioncmds.c#L1067-L1097).
The engine does not infer a stability promise. A function that reads tables may be
STABLE or VOLATILE. Declaring that read IMMUTABLE fails at CREATE. The engine
conservatively applies that restriction to a scalar query even without FROM. A STABLE call
with constant arguments still runs for each row that evaluates it. STRICT skips the
body for a NULL argument, including any query in that body. Domain arguments are coerced
and checked before STRICT bypasses a body on NULL. Thus a bad domain value still fails
when another argument is NULL; a NOT NULL domain rejects NULL before strict dispatch.
A function cannot promise greater stability than any function it calls. Table and domain
CHECKs and partial index predicates require immutable calls. Neither they nor DEFAULTs
admit table reads through another function. Index keys accept column names only.
Functions share the engine namespace and E2's
storage-type overload identity. Domain names in SQL function signatures persist, and their
bounds and checks apply to arguments before dispatch and results after body execution.
Parameters keep their domain identity inside the body: a domain-specific cast is selected for
both a direct domain-column argument and an argument explicitly CAST to that domain, also after
reopen. Return-domain checks accept the same supported widening as column and argument checks,
including INTEGER to a BIGINT check parameter. Strict checks skip NULL; CALLED ON NULL INPUT
checks receive it, and a NOT NULL result domain still rejects it.
The invocation collation becomes the parameter collation inside the body: a case-insensitive
column or explicit COLLATE affects comparisons and LIKE, and string results use it for ordering
and grouping. A call without an input collation uses the database default. Body variants are
bound once per collation and reused. Domain-over-domain remains excluded.

Every persisted function call in table/domain CHECKs, column/domain DEFAULTs and SQL bodies
records its normalized name and resolved parameter signature beside canonical SQL. A later
overload never rebinds these calls, including after reopen with different engine registrations.
DROP dependencies use the same identities. A missing recorded identity or a native signature
whose volatility has weakened below the persisted use's requirement follows CS01009. The
database opens and stored rows remain readable; affected writes fail, including through SQL
wrappers and domain CHECKs, including domains in casts and function parameter/result types.
Reopening with the original compatible registration restores use.
New declarations still reject incompatible volatility. CHECK rechecks Immutable-only admission
on every bind. Domain defaults remain literal-only
and carry an empty call list. Call vectors were introduced in format 10. Table, view
and column identities use the existing dependency list in the function record.
Set-returning definitions keep the canonical TABLE or SETOF declaration in the
function's existing return type field and the SELECT in the body field.
The current record-space format is 57, with no compatibility reader.
Format 28 adds the internal sequence definition and reservation records (#1717). Relation-name
collisions involving an existing sequence use CS03070 (42P07), as sequence creation does for any
occupied relation name; the diagnostic names the existing kind. Table-on-table collisions retain
CS03049. Standalone sequence SQL syntax is delivered by SQ-S2; identity integration is delivered by SQ-S3.

Domains share E3's type namespace and coercion/check path. Columns inherit their domain's
literal default unless they supply one; explicit DEFAULT NULL overrides inheritance. Domain
bounds and NOT NULL apply on writes and CAST. SQL definitions persist as canonical expressions.
**DROP FUNCTION** takes an explicit parameter-type list, including `()` for a zero-argument
function. A dependent function or domain, view, CHECK, DEFAULT or partial index predicate
blocks DROP. DROP FUNCTION CASCADE is outside the dialect. DROP TABLE, DROP VIEW and
DROP FUNCTION each refuse an object read or called by a function and name one dependent
(CS03302). The same guard covers DROP COLUMN, RENAME TABLE, RENAME COLUMN and changes
to the type or modifiers of a column the body reads. DROP DOMAIN also checks casts and
domain columns. Ordinary DDL cannot drop Schema-owned objects. Engine registrations cannot be dropped.
DROP FUNCTION checks the requested normalized signature. An engine-registered overload is
CS03303; an absent overload is CS01009 (42883) even when the engine registers another overload
with the same name. Type aliases and function-name casing do not change that identity.

Column defaults admit variable-free scalar expressions with Immutable, Stable or Volatile calls that do not reach a query body. Domain, typed DefaultSql and SDK defaults remain literal-only. ADD COLUMN freezes a nonvolatile expression once into the independent missing-value literal; volatile defaults on live rows report CS03027 naming the column because table rewrites are tracked by #1447. SET/DROP DEFAULT changes only the insert default. Canonical expression text and resolved call identities survive reopen through the persisted-definition ceiling parser.

| Code | Meaning |
| --- | --- |
| CS03301 | Invalid, recursive or volatility-incompatible SQL definition; absent domain requested by DROP. Duplicate functions use CS03065 (42723); missing/unresolved functions use CS01009 (42883). |
| CS03302 | A persisted definition or column depends on the object being dropped or changed. The error names a dependent. |
| CS03303 | SQL attempted to drop an engine-registered function/type. |
| CS03304 | OR REPLACE would change the return type of an existing function. |
| CS03305 | OR REPLACE would change an existing input parameter's name. |
| CS03306 | OR REPLACE would change a parameter type within the same storage signature. |
| CS03307 | A function declared IMMUTABLE reads a relation. |
| CS03308 | Replacing a function would change which live rows a partial index includes. |
| CS04003 | A transaction tries to combine a function replacement with other changes or to create a new signature. |
| CS04064 | The catalog changed before a pending replacement could commit. |
| CK00001 | The declaration specifies a language other than SQL or uses a set operation as the body of a set-returning function. |
| CS03201 | A script checksum, identity, completed target or object claim is inconsistent, or publication does not match the actual mutation and exact preceding receipt/generation. |
| CS03202 | Verify requires a complete receipt with the declared checksum. |
| CS03203 | Transaction control inside a declared script; the runner owns transactions. |
| CS03204 | A script statement failed or attempted to adopt an existing table or index. |
| CS03206 | A script supplier returned an invalid declaration or duplicate name. |

Definition-binding CS03301 rejections carry the code separately from their message in
DatabaseException.Diagnostics. The span identifies the offending expression, or the statement
when a parameter/type has no separate token location. Binding retained catalog metadata uses its
canonical expression/type fragment when the original declaration is unavailable. In particular,
CREATE TABLE c (id INT CHECK (id)); locates id in CHECK, and DROP DOMAIN absent; locates DROP.
The in-process message is unprefixed; the SQL server sends structured diagnostics.

SqlDatabaseBuilder.Script(name, sql) and Scripts(supply) run in declaration order. Names are
case-sensitive, unique and at most 128 characters. Exact UTF-8 bodies are SHA-256 checked;
whitespace changes the checksum. Static parsing precedes file I/O. Lexical semicolon splitting
respects strings, quoted names and comments. Deleting a declaration undoes nothing. Each statement
commits with a receipt; crash recovery resumes after its committed prefix, including DML.
DDL receipts certify the catalog's actual mutation: its target must match the parsed statement,
and its preceding receipt and generation must still match before commit. The catalog derives the
object claims. An IF EXISTS drop of an absent object completes its receipt without advancing
DDL generation. Outside the unchanged digest/generation O(1) skip, Apply and Verify validate every
completed statement's target and created-object claims against the declared SQL. Function receipts
retain the CREATE definition's or bound DROP request's parameter type spellings together with the
actual signature, so removed or redefined domains do not prevent validation of completed statements.
An inconsistency is `CS03201`; Verify still requires every declared script to be complete.
Build calls suppliers after opening the database and before running any script on it.
Verify checks completed receipts without executing scripts. Each script can change
objects provisioned by previous scripts. Ordinary session DDL respects their ownership.

The optional `Sql.Schema.Migrations` library compares the declaration with the latest
document in `dbo.__cohesion_schema`. It supplies one script per transition. The final
INSERT records the target, so a retry uses the same source and target documents.
The engine can finish a receipt even when this INSERT already committed.
A changed target during an unfinished transition is refused (CS03202).
An earlier target passes through the destructive-change gate (CS03105).
Verify compares the target to the record (CS03103). The engine tracks only scripts.
SDK schema extraction refuses Script and Scripts calls with COHDBSDK110.

The add-on can add, drop or replace a named primary key, as a destructive change.
The planner refuses in-place domain redefinition before any script runs in that
database. SQL has no
column-reorder operation. The add-on ignores declaration order for surviving columns
and appends new columns. A pure reorder records a revision with no table change.
`SELECT *` and `INSERT` without a column list follow physical order. Name columns
explicitly to keep fresh and upgraded databases interchangeable. SDK migration files
contain the same ordered DDL with a comment header. A pure reorder produces no DDL,
so the SDK reports no changes and writes no migration or baseline.

## Quoted calls (#1103 review)

A quoted identifier followed by parentheses is a function call. Executable value-window
names retain their call tree, including quoted spellings; the binder requires OVER.
Deferred frame/value modifiers remain contextual capability refusals. Quoting a name
without parentheses keeps it a column reference, including `"sqrt"` and `"current_date"`.
Declared executable calls such as `"abs"(id)` remain executable. Unknown function names
continue to be resolved by the engine's function catalog during planning.

PostgreSQL preserves delimited spelling in `src/backend/parser/scan.l:773-783`, folds
unquoted identifiers at `scan.l:1067`, and looks up that name through
`src/backend/parser/parse_func.c:1608` and `src/backend/catalog/namespace.c:1237`.
This is the reference for the quoted unsupported-vocabulary comparison; it must not fold
quoted names to match uppercase vocabulary entries.

## Diagnostic completion (#1103 review)

| Code | Meaning | PostgreSQL SQLSTATE |
| --- | --- | --- |
| `CS01015` | Unknown column, including a DDL column reference | 42703 (`undefined_column`) |
| `CS04021` | A mutation targets a read-only system relation | 25006 (read-only SQL transaction, analogous restriction) |
| `CS02022` | A non-temporal CAST input, stored-column assignment, or unknown CASE/COALESCE alternative (including a skipped alternative) has invalid text representation | 22P02 |
| `CS03024` | A column that disallows NULL receives NULL, including DEFAULT with no declared default | 23502 (`not_null_violation`) |
| `CS03025` | An identity definition, explicit assignment, ALTER or backfill violates its generation contract | 428C9 (`generated_always`) for explicit ALWAYS assignments; allocator exhaustion retains CS02002 (22003) |
| `CS01026` | Duplicate CTE name or missing relation matching a later sibling, before reading rows | 42712 / 42P01 |
| `CS02003` | Set-operation column types cannot be matched by implicit conversion; names both types and the one-based position | 42804 |

NOT NULL failures carry one error diagnostic naming the column and the executing statement's
span when source text is available. The existing missing-default and explicit-NULL message texts are unchanged.
PostgreSQL raises the same constraint category in `src/backend/executor/execMain.c:2268-2274`.
Execution-time diagnostic work #1653 now treats NOT NULL as done; `CS01023` belongs to #1102.

Execution and DDL diagnostic completion (#1653) uses the following additional mappings.
Codes are separate from in-process message text; wire errors carry codes in Diagnostics.
Unlocated execution failures receive the statement span; a more precise current-statement expression span is
preserved. Locations from persisted CHECK/DEFAULT/function text and synthetic provisioning carriers are discarded
before the statement fallback, even when their numeric offsets happen to fit inside the statement. These are the parser's existing locations: SELECT query tails can extend beyond
the root location (parser span completion remains separate work). Failures during database open have no statement text. DEFAULT wrappers retain
the original diagnostic carrier and cause. The live execution conformance corpus covers these
families in process and over the wire, including transaction and connection reuse. Previously uncoded
execution failures carry categorized `CS` identities in diagnostics and begin with `CSxxxxx:` in
wire error text (`CS033xx` for registered definitions), as assigned by the
[Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md). Framing is unchanged;
the diagnostic fixes introduce no persisted-format change beyond #1422's format-26/v8 fence.

| Code | Meaning | PostgreSQL SQLSTATE |
| --- | --- | --- |
| `CS02046` | Scalar subquery returns more than one row | 21000 (`cardinality_violation`) |
| `CS02047` | Malformed temporal text in assignment, DEFAULT or CAST | 22007 (`invalid_datetime_format`) |
| `CS02048` | Calendar, clock or offset field out of range in assignment, DEFAULT or CAST | 22008 (`datetime_field_overflow`) |
| `CS03049` | Table or index name already exists, including provisioning collisions | 42P07 (`duplicate_table`) |
| `CS03050` | Constraint or non-function SQL definition name already exists | 42710 (`duplicate_object`) |
| `CS01051` | Missing table during execution/DDL | 42P01 (`undefined_table`) |
| `CS01052` | Missing constraint, index, collation or other catalog object; missing schemas retain CS01028 / 3F000 | 42704 (`undefined_object`) |
| `CS03053` | Invalid table definition, including nullable primary key or dropping the last column | 42P16 (`invalid_table_definition`) |
| `CS03054` | Invalid FOREIGN KEY column lists or referenced key is not unique | 42830 (`invalid_foreign_key`) |
| `CS02055` | Incompatible store value, DEFAULT, FOREIGN KEY column type, CHECK function result or compared values | 42804 (`datatype_mismatch`) |
| `CS03056` | DDL refused because constraints or indexes depend on the object; namespace RESTRICT retains CS03030 | 2BP01 (`dependent_objects_still_exist`) |
| `CS05057` | Unsupported execution/DDL operation | 0A000 (`feature_not_supported`) |
| `CS06058` | Stored text that does not parse as one expression, or a damaged missing-value literal | XX001 (`data_corrupted`) |
| `CS06059` | Malformed persisted SQL catalog metadata, including truncated typed records; retains page/slot and original cause | XX001 (`data_corrupted`) |
| `CS06060` | Unsupported SQL catalog metadata format or version; earlier/future metadata is refused without an upgrade reader | 0A000 (`feature_not_supported`) |
| `CS03059` | Expression cannot be stored as a valid deterministic row definition | 42P17 (`invalid_object_definition`) |
| `CS05060` | Executor/catalog invariant failure, including unavailable constraint indexes or freshly rendered CREATE VIEW text that cannot reload | XX000 (`internal_error`) |
| `CS05068` | UPDATE target matched by multiple source associations; refused before writes | 21000 (`cardinality_violation`) |
| `CS03061` | Column already exists | 42701 (`duplicate_column`) |
| `CS02062` | INTERVAL duration overflow in assignment, DEFAULT or CAST | 22015 (`interval_field_overflow`) |
| `CS02063` | FOREIGN KEY columns have incompatible collations | 42P21 (`collation_mismatch`) |
| `CS02064` | ALTER COLUMN TYPE old value, USING result or dependent DEFAULT has no assignment cast | 42804 (`datatype_mismatch`) |
| `CS04064` | Retryable conflict when a row that a Snapshot transaction selects or merges changed before its lock was granted (elsewhere the statement begins again, and reports this only after ten tries), or the catalog changed before a pending function replacement could commit | 40001 (`serialization_failure`) |
| `CS04066` | TRUNCATE inside an explicit transaction | 25001 (`active_sql_transaction`) |
| `CS04071` | SET TRANSACTION outside a transaction block | 25000 (`invalid_transaction_state`) |
| `CS04072` | SET TRANSACTION after data or during an operation | 25001 (`active_sql_transaction`) |
| `CS04073` | SERIALIZABLE text isolation is unsupported | 0A000 (`feature_not_supported`) |
| `CS04065` | Hard lock deadlock that the statement could not end by beginning again; roll back the victim transaction before retrying | 40P01 (`deadlock_detected`) |
| `CS03065` | Function signature already exists | 42723 (`duplicate_function`) |
| `CS03067` | TRUNCATE omits a required referencing table | 0A000 (`feature_not_supported`) |
| `CS03066` | Compiled-schema ownership refuses session DDL | 42501 (`insufficient_privilege`) |

Definition dependency refusals retain `CS03302` (2BP01), and engine-registered
function/type drops retain `CS03303` (0A000), now carried as structured diagnostics.
The mappings follow PostgreSQL `src/backend/utils/errcodes.txt:119,157,166-179,206,280,346-398,499-500`.

Numeric CAST range/precision faults use existing `CS02002` (22003), division/remainder by zero
uses `CS02001` (22012), and operand-type errors including NOT and binary arithmetic
use `CS02003` (42804). Unsupported evaluator nodes/operators use `CS05013`.
The carrier retains an available expression span at runtime and during LIMIT/OFFSET
planning. Column-scope failures use the offending column span, including INSERT VALUES.
PostgreSQL's corresponding data exception codes are declared in
`src/backend/utils/errcodes.txt:168,206,197` (22012, 22P02, 22003).

## Wire diagnostics (#1105)

On the wire, Warning and Error diagnostics retain code, severity, message and source span over the model wire within the 4,096-entry and 1 MiB limits. Overflow retains a leading prefix plus CK07001 with exact omission counts, preserving the original failure text or successful result and a usable session. Null/empty code and message fields decode as null. Information diagnostics are omitted.

## Concurrent foreign-key catalog changes (#1198)

Before reading rows, DML refreshes adjacent foreign-key definitions changed during an
object-lock wait, including ADD COLUMN and removal of a child table or constraint. The engine
replans a statement whose target definition changed. If a fixed snapshot still requires a
replaced table, the statement reports `CS04006`. Run it in a new transaction.

### Text conversion diagnostics and persisted defaults (#1422)

Temporal assignment, DEFAULT and CAST use one reader classification: CS02047 / 22007 for
bad format, CS02048 / 22008 for calendar, clock or offset fields outside range, and
CS02062 / 22015 for interval duration overflow. The reader records the reason explicitly;
SQL does not infer it from a CLR exception type. This follows PostgreSQL datetime.c:4247-4290.
REAL and DOUBLE text retain CS02022 / 22P02 for malformed input and CS02002 / 22003
for overflow/underflow. Floating assignment rejects 1,000 and overflowing 1e400, as CAST does.

Catalog format 57 and compiled-schema v14 refuse earlier definitions rather than reinterpret
retained default text. Format-25 INTERVAL defaults such as '12' (formerly days) and
'2.03:04:05.1234567' are never rebound by this engine. A catalog refusal carries CS06041;
a schema refusal uses InvalidDocument at schema.format. Export with the writing engine,
recreate, rebuild and reapply the declaration (#1152); no compatibility reader is provided.

Unknown COLLATE names are syntactically valid identifiers and fail during binding with
CS01052 / 42704, including declarations with DEFAULT context. A missing collation in a stored
definition gives CS01111 / 42P17 on use. Culture-aware and user-defined collation creation
remain unsupported. Quoted names use the ordinary delimited-identifier decoding.

## DDL workspace verification (#1444)

Constraint validation streams rows and unique-index validation walks adjacent live keys.
The cross-platform regression guard attributes row/key retention, separately from unrelated
managed-heap activity; this verification change adds no SQL syntax, error code or format version.

## Structured failure tracing (#1350)

Thrown statement failures report their structured diagnostic code without exposing statement
text in tracing. Offline and unconfirmed-commit exception detail is unprefixed; Diagnostics
carries the existing model code. This adds no language syntax or diagnostic number.

### Cascade work guard (#1285)

ON DELETE CASCADE keeps its existing results and transaction semantics. Its fan-out regression guard now compares physical B-tree entry-directory reads for four 4,000-child cascades against one 16,000-child cascade in the same tree, with less than 2× work per child. It verifies the surviving bystander and uses no duration to decide correctness. No SQL syntax, diagnostic or format changes accompany the test change.

## Safe index-history reclamation (#1195)

Background and unique-insert B-tree pruning preserve the statement's snapshot and all existing
language results. The shared coordinator supplies the safe horizon; ending the oldest reader
allows later maintenance to remove its dead physical index versions. This changes no syntax,
diagnostic code, wire contract or on-disk format.


## Storage decode failures (#1372)

A malformed confirmed stored record that a statement decodes fails execution with the existing
corruption diagnostic and physical page/slot context. It is not a missing row, document or graph
element. D1 confirms the copy before decoding; this adds no syntax, SQLSTATE or format version.
Valid data retains the same language results.

## Cascading DELETE lock retries (#1420)

DELETE's cascade, SET NULL and SET DEFAULT actions are prepared before physical mutation.
A refused row, table-intent, parent-reference or unique-key lock releases new attempt grants
on the first two refusals, waits, keeps that waited grant and restarts preparation. From the
third refusal of that statement onward, new closure grants are retained and refused resources
queue normally with deadlock detection. Earlier transaction grants and their
upgrades remain held. A failed unapplied preparation, including caller cancellation, releases
its new statement grants, including cancellation at the apply gate before admission;
an offline owner or started physical apply keeps its existing lock
ownership. The statement deadline spans all retries. Fixed snapshots and first-updater-wins
remain enforced, so rebuilding an undone child candidate can instead expose the direct parent's
committed-replacement conflict. Soft queue cycles may be reordered without a victim; genuine
held-lock cycles make the victim begin again or remain retryable deadlocks. Hard deadlocks carry
structured `CS04065`, mapped
to SQLSTATE `40P01` (PostgreSQL `src/backend/utils/errcodes.txt:334`). Under statement atomicity,
the explicit victim transaction remains active with earlier work and locks; its caller must
roll it back before retrying so surviving waiters can progress. Auto-commit rolls back its
one-statement transaction. SQLSTATE remains a documented mapping of the diagnostic code,
without a separate wire field. Results are returned only after the complete statement succeeds.

### Probe costs and SELECT analysis (#1522, D3)

No persisted statistics or standalone ANALYZE maintenance exists. Candidate index ranges are
counted under the statement snapshot with initial limits of 512 physical entries and 32 page visits.
Invisible entries and the stopping key consume physical work. An unfinished count is a lower
bound, explicitly labelled in EXPLAIN. A selected index range of at most 16 candidates needs
no base-table count. Join estimates are collected only for hash or competing index choices;
complete unique probes need none. Counting uses the tree read latch and validates catalog
identities without taking transaction object locks. A join whose WHERE leads to the rows of its
first table also reads the rows on that way here (see [Joins](#joins-1019-1525)). It gives up as
soon as they cost more than the way saves. Unindexed equijoins can use HashJoin
regardless of actual size: an unknown input estimate is 4096, including an empty or tiny input
without a countable index. Full ON/WHERE residuals, duplicate keys, NULL and LEFT semantics remain.
An ON condition referencing any derived String/Json/Character column retains nested loops to
preserve deferred collation errors. Eligible root hash joins, plain hash aggregation and
DISTINCT spill as described above; other shapes retain their existing memory refusal.

`SqlDatabaseEngineOptions.StatementMemoryBudget` defaults to 67108864 bytes and must be positive.
It limits concurrently live hash builds and other statement buffers. MERGE, UPDATE FROM
and DELETE USING share the join and temporary file rules of SELECT. Selected targets,
associations, proposed values and referential writes also count. They remain in memory
until apply. A hash build shares its payload charge with any retained alias.
An exhausted joined statement refuses before any write and releases memory on success, failure or
cancellation. CTAS also charges its retained source result and copy buffers, as described in the CTAS contract. Budget exhaustion reports
`CS05067` (53200, out_of_memory). Index builds also refuse CS05067 when their charged chunk workspace exceeds the grant (#1808): CREATE [UNIQUE] INDEX and UNIQUE/PRIMARY KEY constraints report it directly. Declared scripts retain the wrapped diagnostic. Plain SELECT also charges nested-loop inners, normalized
join child buffers, staged matches, group keys and aggregate state, aggregate DISTINCT tuples
and ordered inputs, full sorts and bounded top-N heaps, output rows and DISTINCT sets,
materialized results retained by consumers, derived/view/CTE caches, independent subquery
values and correlated vectors, and set operands, seen sets and counts. Each operator reserves
before retaining an entry and releases on consumption or scope exit, including cancellation
and failure. Child result charges unwind before return; consumers re-admit retained results.
Costs follow retained rows, never list capacity. CTAS source admission counts only rows kept
after pagination, including sequence OFFSET queries (#1762). CTAS sources charge like any
SELECT, including sort/group state and relation caches; both sequence and sequence-free
1,001-key grouped OFFSET forms refuse at 8 KiB, while equal kept outputs have equal admission.
Window buffers absent from the window ledger also charge; ledger-owned rows and vectors
keep that owner. An independent cache first materialized in a window remains charged for
the statement. When plain bytes fill the grant first, refusal reports CS05067, including statements whose
earlier ledger would later refuse with CS05079 or CS05094. With no plain bytes live, window
and SQL/JSON grant refusals retain their specific code. Statement memory refusal aborts input
immediately, including input with a later error, except when an eligible root sort, hash join, normalized join buffer,
plain hash aggregation/DISTINCT, set operation or nested-loop inner hands retained state to temp storage under the same grant. A cell of at least 256 B (113 UTF-16 characters for a string) pays its payload once per
buffer owner by reference identity, plus a fixed 64 B per distinct wide-cell map entry
(#1776, SQ-L1c). Further references pay their array slots; smaller cells still pay per
reference. Equal but separate objects, including binary clones, each pay. Output and ordering
keys share their collector map. Two live buffers each pay, bounding repeated-payload
overcharge by simultaneously live owners rather than rows. Hash builds still charge each reference.
Maps release with their buffer;
heap replacement removes dead identities immediately. Plan-sized traversal and
current-row state, storage iterator scratch and transient planning remain outside the grant.
SELECT-only `EXPLAIN ANALYZE` runs normal query expressions, including application functions, and
returns the existing eight-column plan description. `actual_rows` counts candidates before
residuals on instrumented nodes, rather than final output cardinality. `estimated_rows` and
probe/heuristic qualifications appear in access and JoinStep nodes. Plain EXPLAIN never runs its
wrapped statement and has NULL actual counts. If a definition changes during a lock wait,
the engine replans. Unmeasured counts remain NULL in either form.
Repeated correlated invocations accumulate on the child nodes. A parent's candidate count
excludes descendant work, while statement-wide physical-work totals include every invocation.
Single-source derived SELECTs count the candidates read from that source. Repeated view
references keep separate analysis counters even when their immutable body plan is cached.

## Sql diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

## Modifier diagnostic templates (#1470)

Type-modifier refusal templates come from each consuming assembly's generated resources. Runtime, schema and SDK consumers share the same grammar and text. Diagnostic identities, SQLSTATEs, accepted declarations and canonical modifier spelling are unchanged.

CREATE INDEX and constraint backfills retain the table writer lock across bounded chunks and wait for journal admission outside the apply gate between chunks. A single publication makes the build durable and visible. A refused or cancelled build leaves no visible definition and its committed owner pages are reclaimed after the safe horizon. DROP INDEX requests reclamation immediately. Readers with older snapshots retain the tree until their pins end (#1808).
