# Assimalign.Cohesion.Database.Sql.Language — Design

## Spatial declarations and expressions

Geometry and geography are contextual type names. The shared type descriptor
carries the family. The column and cast nodes retain normalized type text
including any subtype and SRID, so rendering and reparsing retain all
constraints without treating them as scalar length or precision. Declaration
validation rejects unknown kinds, dimensions and unsupported SRIDs before
catalog publication. A spatial typed literal lowers to the same cast as
explicit CAST and the postfix form. For a geography subtype, both declarations
and casts record SRID 4326 when the SRID is omitted or zero. Bare GEOGRAPHY
has no modifier. A planar SRID of zero remains zero.

The binder resolves a spatial domain to its declared subtype and SRID.
`CREATE TABLE AS` uses the declared type of a column reference or cast
without inspecting rows. The planner checks window partition keys for
comparability before execution, including on empty inputs.

Spatial functions are ordinary immutable strict overloads. The existing
generic operator nodes own `&&` and `<->`. Binding uses operand types to
choose spatial overlap or distance, array overlap or text search. No lexer
precedence or token boundary changes. The result of spatial overlap is
Boolean and spatial distance is double precision, so both can feed ordinary
predicates and the latter can order rows.

## Parser entry contract (#1264)

SQL uses the shared non-virtual QueryParser.Parse template. The model supplies protected
grammar core; the base constructs the profile lexer and runs analyzers.
SQL checks the cost of a source copy before grammar work. If the copy exceeds the parse
limit, the refusal carries empty text. Otherwise ParseCore stamps the retained text on
the root, including empty and diagnostic-only expressions. Analyzers read that text, matching OQL
and GQL; SQL keeps its existing caller-managed threading policy.
The [Language audit](../../Assimalign.Cohesion.Database.Language/docs/DESIGN.md#parser-and-analyzer-type-shape-audit-1264)
records the constructor, options and analyzer decisions. Grammar, diagnostics and conformance
corpora retain their existing behavior.


## SELECT locking clauses

Only the statement root and the query described by EXPLAIN can carry a lock.
The parser passes this context through grouping parentheses and the main query
after WITH. Subqueries, CTE definitions and query consumers such as INSERT start
in a nested context. A parenthesized query can become a set operand after its
tail has parsed, so constructing a set operation also checks both operands.

`SqlSelectExpression.Locking` holds the optional lock clause.
The renderer emits the strength after pagination, the OF names in source order
and any explicit wait policy. These are contextual SELECT forms. They reserve
no new keywords and leave the declared-clause count unchanged. The parser rejects
set operations, DISTINCT, GROUP BY and HAVING. The SQL engine resolves targets,
functions and physical row identities before acquiring row locks.
See [SELECT locking clauses](DIALECT.md#select-locking-clauses) for the codes.

## Root sort spill conformance (#1789)

Set-operation and nested-loop conformance covers input-order stages, partition-local bag
counts and representatives, common-type conversion, CTE/CTAS consumers, quota-zero and
archived-base grant sweeps, fitting allocation pins on ARM64/x64, callback identity gates,
stage lifetime, crash-image convergence and heap bounds with real-path retention mutants.

SqlSortSpillConformanceTests extends the executable SQL corpus with root ORDER BY and ordered
DISTINCT spill, stable evaluation and representative selection, lazy repeatable delivery,
located CK05 failures and retained-grant refusals. Grammar and wire formats are unchanged.
DIALECT records SELECT spill eligibility and default quota capacity. Unordered root and ordered-index delivery, independent nested SELECT permission, retained relation files, resident hash-aggregation output and consumed CTAS source credit (#1838) share the retained-output checks. The grant sweep compares spilling points with a fitting 64 MiB execution. Quota-zero checks require points needing no temporary space to keep completing; recorded reference points are compared only when supplied. Live bounds catch retention that grows with row count, and a weak-reference assertion catches a kept prefix. The seed 178903
generator adds 2,048 statements crossing root sources, typed keys, volatile and sequence
positions, empty windows and row failures; comparisons retain CLR types and exact binary
and floating-point representations. The hash differential also compares decimal.GetBits,
repeated groups across handoff, NaN/signed-zero and collated keys, extrema ties, sequences in
aggregate arguments and row-N failures against an original materialized reference (#1789). Eighteen additional seeded shapes cover independent volatile
projections in the staged-source sorter and runtime refusal of application-produced binary keys
and cells; the dialect records decoded-row admission and preservation of fitting aliases. Cancellation belongs to an enumeration, while real
temporary failures remain coded and terminal for the result.

Partitioned window verification extends this corpus with partitioned window input/output runs, per-group key and
ordinal sorts, shared-key evaluation order, existing frames and visit caps, grouped input,
CTAS, quota-zero and exact grant boundaries, crash-image convergence and during-operation
live-heap checks that reject retained partition rows and per-row boxes. Oversized single
partitions retain the existing window refusal pending paged partition access.

## COPY export grammar

SqlCopyToExpression carries a table with an ordered column list or a query body. The
query form parses SELECT, set operations and WITH through the ordinary query grammar.
Its capability scan begins inside the opening parenthesis and ends at the matching close,
so a root CTE and nested SELECTs have the same scope as in a standalone query.
Both forms retain immutable resolved SqlCopyOptions and use the existing COPY TO STDOUT
profile clause. SELECT INTO and utility statements have permanent refusals CS01077 and
CS01078. Data-modifying statements and CTE bodies use CK00001.
COPY and its option words remain contextual, preserving every existing identifier and persisted
expression. The profile adds COPY TO STDOUT beside TRUNCATE (+1 clause). The parser validates
option duplicates and incompatibilities before execution; the renderer emits explicit defaults.
The language and engine conformance corpora and DIALECT specify PostgreSQL source references,
formatting differences, parenthesized-only option grammar and deliberate refusals. CS01070 is an
invalid option; CS01071 is an invalid output-column selection. No persisted syntax changes.
The execution corpus also verifies table-scoped COPY scan cost, byte-sized delivery batches,
shared embedded-session admission and cancellation. DIALECT records these contracts.
Numeric precision and VARBINARY tightening validate visible rows; obsolete historical literals
decode without the new bound. DIALECT and the engine conformance corpus cover both outcomes (#1778).
Deferred admission includes new table names before binding and reserves FK neighbours only when
their constraints, either owner or matching parent key trees change (#1778).

## Savepoint grammar and rendering (#1726, XT-4)

Transaction AST nodes retain the normalized SavepointName. The contextual parser and renderer
accept standalone SAVEPOINT, RELEASE and ROLLBACK TO; the three adjacent profile clauses and
complete-statement/execution corpora advance together. Core spelling follows ISO, optional
SAVEPOINT follows PostgreSQL. Unquoted names fold to lowercase; quoted names preserve case.
See DIALECT for scope lifetime, failure rules and the in-process/wire conformance corpus.
The parser and renderer corpus covers both TO forms with no modifier or WORK and TRANSACTION (PostgreSQL src/backend/parser/gram.y:11414-11431,11483-11486).

## Index key order grammar (#1631, SQ-K1)

SqlCreateIndexExpression.KeyOrders retains effective per-column direction and NULL placement.
The parser accepts ASC/DESC before NULLS FIRST/LAST, once each. Defaults are ASC NULLS FIRST
and DESC NULLS LAST (#1787, SQ-K4), matching ORDER BY. This deliberately differs from PostgreSQL
src/backend/commands/indexcmds.c:2263-2270. Rendering omits these default options. Zero is
AscendingNullsFirst in all three key-order enums; bit 0 means NULLS LAST and bit 1 means DESC. Constraint column lists retain their column-only grammar and coded
syntax refusal (PostgreSQL src/backend/parser/gram.y:4321,8422-8495). The profile gains one
clause; parser completeness and positive/negative and live execution corpora cover it. SQ-K1
changes no ORDER BY grammar or result wire types. SQ-K3 adds engine order matching, forward/
backward sort avoidance and order costing; the live index-order corpus now asserts both scan
directions and zero retained sort rows (see DIALECT). NULL placement is ignored only for
keys proven non-NULL by declarations, equality prefixes, mandatory local NULL rejection or a
proven partial predicate. Strict comparison NULL rejection shares SQ-P2's rule, including
parameter operands; OR/NOT and outer NULL extension provide no proof. The live corpus also
covers default ORDER BY against default indexes on primary keys and filtered nullable keys.
SQL format 57 and compiled schema v14 fence the
persisted contract; earlier artifacts are refused, with no upgrade reader.


### Text search syntax

FULLTEXT and config are read by spelling in CREATE INDEX after USING and WITH.
SqlCreateIndexExpression.Method selects SqlIndexMethod.BTree, FullText or
Spatial. FullTextConfig holds only the text configuration. SpatialExtent is
a nullable SqlSpatialExtent with four double ordinates. The parser recognizes
SPATIAL and the four option names contextually, requires a single unordered key
and validates the complete box. The renderer writes explicit bounds in canonical
order with invariant round-trip numbers. Omitted bounds stay absent until SQL
resolves the base type, domain and declared SRID. An omitted config on
a full-text index becomes english, so a rendered definition is self-contained.
The type parser accepts TSVECTOR and TSQUERY as expression cast targets and
rewrites typed literals to the same cast node. Declaration types stay closed.
The lexer keeps `@@` together in `v@@q` and splits `<@@q` after the first
at sign to preserve the parameter. The parser combines adjacent `<` and
`@` for inverse containment only when the second token is exactly `@`.
It combines `<` and `->` into a three-character phrase operator. These
binary operators share concatenation precedence. Prefix `!!` has its own
unary node. The parser uses `DoubleAmpersand` for `&&`, `Contains` for `@>`
and `ContainedBy` for `<@`. The binder uses operand types to distinguish
array overlap from query conjunction and array containment from JSONB
containment in either direction. The parser represents `||` as `DoublePipe`.
The binder selects string or array concatenation, or disjunction for two
full-text queries. The renderer needs only the spelling and precedence.
No search word becomes reserved.

The current record-space format is 57. Sql persists index predicates independently
of this parser assembly. Earlier catalog formats are refused without conversion.


## Included index columns

`SqlCreateIndexExpression.IncludedColumns` retains the ordered names after the key list
and before the optional predicate. INCLUDE is contextual. The parser shares the strict
parenthesized column-name grammar used by INSERT. The renderer quotes each identifier
and writes the clause in the same position. The key and key-order lists continue to
describe only comparison keys. The index definition persists the included names in the SQL catalog.
Compiled-schema v14 stores the names in `IncludedColumns`.
The profile measures CREATE INDEX INCLUDE separately.

## Partial index grammar (#1630, SQ-P1/SQ-P2)

SqlCreateIndexExpression.Predicate retains the optional WHERE tree. The canonical statement
renderer emits it after the ordered column list; scalar predicate rendering is unchanged.
The profile adds CREATE INDEX WHERE beside CREATE INDEX (+1 clause). Parser completeness,
positive/negative conformance and rendering cases advance together. CREATE INDEX subqueries
reach engine predicate validation and fail with CS05091. They are never executable predicates.
SQ-P2 adds conservative implication and proven access selection; see DIALECT.
The execution conformance corpus covers bounded runtime cast slots, registration changes on
reopen, and constraint/creation-order arbitration with deferred partial-predicate failures.
It also covers JSON/JSONB runtime representations and domains, complete creation diagnostics,
function-environment refresh, and bulk failure markers that retain no predicate exceptions.
The execution conformance corpus also covers converted signed-zero join/DML bounds, unchanged
ordinary plans around unused partial indexes, target-WHERE call validation, folded parameter
provenance and representation-sensitive expression matching. Grammar and formats are unchanged.


ON CONFLICT column targets retain TargetWhere independently of the action's Where. An optional
predicate-pair payload reuses the existing action-WHERE reference slot, preserving old syntax
object sizes and allocations. Parsing and
canonical rendering round trip both predicates; expression/key-direction inference remains outside
the declared grammar. SQL binding implements strong conservative implication, access selection and
arbiter membership, described in DIALECT and Sql DESIGN. No profile clause or format bump is needed.

## Foreign-key ON UPDATE metadata (#1723, SQ-F1)

ON UPDATE accepts CASCADE, SET NULL, SET DEFAULT, RESTRICT and NO ACTION beside ON DELETE,
in either order, once each. Both omitted SQL actions default independently to NO ACTION.
Column REFERENCES, table FOREIGN KEY, ALTER ADD CONSTRAINT and ALTER ADD COLUMN retain the
same normalized OnUpdate property. Malformed/repeated actions use the existing CS00003
syntax diagnostic; action column lists retain CK00001. NO and ACTION stay contextual.
The constraint renderer emits explicit ON DELETE then ON UPDATE actions, independently of
source ordering, and ALTER ADD CONSTRAINT uses that renderer. The profile gains ON UPDATE
(+1 clause); parser/completeness and live engine conformance cover metadata and action execution
on every update path. PostgreSQL src/backend/parser/gram.y:4581-4689 supplies the ordering,
default and action vocabulary. SQ-F2 executes the changing actions and distinguishes immediate
RESTRICT from statement-end NO ACTION; see DIALECT. Actions match the completed direct child
assignments; same-origin revisions converge, different-origin disagreements retain CS05085, and
RETURNING preserves the direct row image before later actions (ri_triggers.c:1274-1313).
Unchanged cells introduce no action proposal. Disagreements compare completed per-origin values,
including first-pass DELETE SET origins, so composite-key intermediate states do not create false
CS05085 failures and mixed DELETE/UPDATE actions cannot silently choose different replacements.

## Window stage (#1526, SQ-W1/SQ-W2/SQ-W3)

SqlWindowExpression holds a function and either OVER name or an inline SqlWindowSpecification.
SqlNamedWindow retains declaration order and a specification's inherited name. The SELECT
node exposes named definitions through `Windows`. The profile advertises eight ranking and
navigation functions plus FIRST_VALUE/LAST_VALUE/NTH_VALUE, OVER, PARTITION, WINDOW,
ROWS, RANGE, GROUPS and EXCLUDE, plus navigation/value-function NULL treatment. SqlWindowFrame and SqlWindowFrameBound retain explicit boundary
kinds and offset expressions, participating in depth, canonical rendering and binding.
The frame retains its exclusion and mode; SqlWindowExpression retains explicit NULL treatment.
FROM FIRST/LAST retain CK00001 because the local PostgreSQL grammar does not implement them. Canonical built-in window names render unquoted, and named
keys participate in view traversal, structural equivalence and child-subquery binding.

Binding, stage placement, diagnostics and memory ownership are described in Sql DESIGN and
[DIALECT.md](DIALECT.md). Parser, profile, keyword and completeness corpora advance together.
Native order-insensitive frame aggregates ignore local ordering during evaluation; fallback
recomputation shares the fixed 1,000,000-input-visit statement cap (CS05084). The corpus includes
ordered/filtered moving frames, RANGE/GROUPS/exclusion membership and NULL treatment. Native
moving states require arguments and FILTER without volatile calls or subqueries; otherwise
frame-head movement restarts evaluation under CS05084
(PostgreSQL executor/nodeWindowAgg.c:3002-3033).
The profile adds three clauses (GROUPS, EXCLUDE, NULL treatment); the contextual unsupported
word table removes GROUPS, EXCLUDE, IGNORE and RESPECT. Window-free AST layout is unchanged.
PostgreSQL references: parser/parse_clause.c:2766-2902 and parser/parse_agg.c:879-994.

## Owned identity syntax (#1717, SQ-S3)

OVERRIDING USER inputs bind and pass assignment checks before their identity values are
discarded, across VALUES, SELECT and MERGE. The dialect also records preserved restart state
through identity type changes, bounded backfill refusal, hidden orphan names and snapshots,
and the intentional inclusion of identity generators in INFORMATION_SCHEMA.SEQUENCES with
8/16/32/64-bit precision. Existing diagnostic identities and grammar remain unchanged.
If a live FK action introduces an unplanned SET DEFAULT sequence dependency, execution
replans with the required sequence grant before evaluating the default or mutating rows.
Ignored VALUES and MERGE INSERT inputs also convert unknown literals under CAST and report
existing constant-fold failures before discard; typed numeric casts and volatile inputs
remain unevaluated. The parser corpus retains these CAST forms for engine validation.

The identity AST retains explicit sequence options, SERIAL aliases lower to built-in integer
BY DEFAULT identities, and ALTER identity actions are separate sealed leaves. INSERT and
MERGE INSERT retain an explicit override enum, and sequence options retain structured owning
table/column references. Renderer and capability profile cover the new forms; contextual
names remain usable. The dialect records one identity per table, root constant sequence
defaults, repeated-option limits and all owner choices. Catalog linkage and crash recovery
belong to Sql. The compiled schema builder does not expose identity columns.

## User statements

CREATE, ALTER and DROP each dispatch on the contextual word USER before any implicit table
form. Each has its own profile clause and sealed statement node. `SqlUserRole` represents the
three role words. The parser requires a role on CREATE, and a password, role or both on ALTER.
External login syntax chooses exactly one issuer and either a subject or a group. User names
follow identifier quoting. The engine applies the database principal builder's value rules.

The parser reads a password as a string or an @parameter, without parsing a scalar expression.
The debugger hides both fields. User statements, including EXPLAIN and syntax recovery, omit
raw root text. Diagnostics keep source positions and suppress token text, including malformed
numeric literals.

## Sequence grammar (#1717, SQ-S2)

NEXT VALUE FOR is selected only after lookahead recognizes all three words. Unquoted
next remains a column, alias, table, and function-argument name in its ordinary positions.

DISCARD ALL uses the session-control statement leaf and a distinct command kind. It is
contextual at the command head, needs complete parsing, and travels over ordinary Execute.
The engine refuses it inside a transaction and clears logical-session state otherwise.
Its named profile capability and parser/live conformance cases cover that complete statement.

NEXT VALUE FOR remains a parsed scalar leaf in RETURNING; the engine refuses that context
with CS03076 before evaluation, following Microsoft's OUTPUT exclusion. nextval() retains
PostgreSQL's separate per-row RETURNING evaluation. Persisted-expression checks visit each
node once rather than recursively walking every node's subtree. Declared CHECK validation starts
that walk once at the predicate root, including subqueries, to retain CS03074 for dependencies.

Sequence outputs independent of ordering evaluate after sorting and before pagination, stopping
after OFFSET + LIMIT. Every path projects qualifying OFFSET rows in their own row scopes before
discarding them, consuming their
sequence values. Rows rejected by WHERE/HAVING consume no projection values.
GROUPING SETS, ROLLUP, CUBE and GROUPING() follow the same sequence row scopes and windows,
including subtotal and empty groups; HAVING runs before projection.
In plain SELECTs and DML sources, unordered sequence projection processes qualifying grouped or
correlated rows individually after WHERE/HAVING, discards OFFSET rows and stops at LIMIT. It
charges retained output rows without buffering inputs for deferred projection. Ordered deferral
charges sort entries, then selected inputs and their projected rows. With fixed ordering collations,
plain and correlated sorts retain at most OFFSET + LIMIT candidates. Deferred collations require
all candidates. Grouped and grouping-set deferral also retains and charges every group that passes
HAVING. Group and aggregate state charge the statement grant with or without sequence outputs.

CREATE/ALTER/DROP SEQUENCE use sealed statement leaves and a closed option list preserving explicit NO bounds and bare RESTART. NEXT VALUE FOR is a scalar leaf; REGCLASS and its PostgreSQL suffix normalize to the existing cast AST. Sequence DDL and NEXT VALUE have independent profile gates and renderer round trips. Existing syntax identities reject malformed or duplicate options; OWNED BY is represented by its owning table and column, or NONE. Five advertised function signatures execute in SQL, with per-row standard sharing independent of nextval. The language and live SQL conformance tables cover all four new clauses; no storage or wire contract changes. See DIALECT for defaults and accepted exclusions.

## Sequence catalog review (#1717)

DIALECT.md distinguishes format 27's TYPE default-assignment flag from current format 57's
sequence records. Existing-sequence relation collisions use CS03070 (42P07) and identify the
existing kind; table-on-table collisions retain their existing identity. The engine conformance
regressions exercise CREATE TABLE, CTAS, RENAME and CREATE VIEW at this boundary. Sequence SQL
syntax is delivered by SQ-S2 as described above.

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
Windows, sorts and set operations consume completed inputs; an unbounded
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
Of the locking strengths, only FOR NO KEY UPDATE and FOR KEY SHARE remain in
the recognized-unsupported vocabulary. The SELECT tail recognizes complete
strengths. Qualified identifiers and implicit aliases retain their ordinary
parsing and incomplete strengths remain syntax errors.

Plain WITH before MERGE shares SELECT CTE binding and materialization. WITH RECURSIVE
before MERGE refuses at the RECURSIVE token with CK00001, even for acyclic lists,
following PostgreSQL `src/backend/parser/parse_merge.c:124-129`.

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

## Joined-DML statement memory (#1715, #1751)

DIALECT.md records CS05067 before writes when retained MERGE, UPDATE FROM or DELETE USING
inputs, associations or selected writes exceed StatementMemoryBudget. Hash builds share that
grant without a second charge for aliased payload. Syntax, AST and persisted formats are unchanged;
the engine's joined-DML memory conformance cases cover refusal and under-budget execution.

## MERGE execution (#1715, SQ-M2/SQ-M3)

DIALECT.md records ordered executable actions, BY SOURCE, old/new target RETURNING,
merge_action(), repeated-target CS05036 and lazy action-owned subqueries. The existing AST,
renderer and grammar are unchanged. Live clause conformance executes MERGE rather than
measuring only EXPLAIN; SQL's design records transaction admission, ReadCommitted target
rechecks and mixed-action final-state foreign keys. The engine and InMemory/TCP corpora cover
these semantics without changing the syntax or advertised clause count.
The final-state corpus also checks old parent keys of directly updated rows removed by a
cascade and immediate uniqueness before FK or SET action constraint failures, including
NOT NULL, CHECK, domain and identity. Retained failures skip parent-row locking, preserving
the statement's diagnostic when an earlier matched parent is stale. Actual target-version conflicts carry
CS04064; shared RI cascade snapshot and matched-parent version checks, host-ended transactions
and abandoned lock owners report CS04005. The review corpus pins both RI
checks alongside the existing coded direct-target conflicts.
The recorded two-session cascade corpus checks transaction-duration old-parent locks when a
direct child update moves into a cascade, for both commit and rollback.

## ALTER TYPE domain rendering (#1447)

SqlColumnDefinition retains the parser's decoded type name separately from its type spelling.
ALTER TYPE renders this structured name with identifier escaping, so a decoded domain name
beginning and ending in quote characters cannot be confused with SQL delimiters. Parser and
direct-AST round trips cover both forms. DIALECT.md records TYPE's assignment-default casts,
narrowing rewrites and persisted CHECK rules; the engine's live conformance corpus exercises them.
SQL format 35 introduced separate physical ownership of index trees. The
grammar, AST and compiled-schema v11 were unchanged.

## TRUNCATE (#1716, SQ-T1)

SqlTruncateExpression stores an immutable ordered list of SqlTruncateTable targets, each with
its ONLY modifier, plus effective restart/cascade flags. TABLE is optional; CONTINUE IDENTITY
and RESTRICT are the defaults. Canonical rendering supplies TABLE and both effective policies.
TRUNCATE adds one keyword and one advertised clause; RESTART/CONTINUE/IDENTITY remain contextual.
Completeness and live conformance cases cover both commands.
The engine's snapshot, closure, identity and reclamation contract is recorded in DIALECT.md.
No public construction bridge or interface is added. Truncate is appended to SqlQueryCommandType;
the existing Begin, Commit and Rollback values remain 9, 10 and 11.

## CREATE TABLE AS (#1716, SQ-T2)

SqlCreateTableAsExpression is a sealed CREATE leaf with an immutable optional complete output-name
list, a query body and effective WithData/IfNotExists flags. The definition-list parser dispatches
to CTAS at AS, including after a parenthesized name list. It shares SELECT/WITH/set grammar,
capability checks and nesting measurement. Canonical rendering supplies the effective data policy.
CREATE TABLE AS adds one advertised clause beside CREATE TABLE, with no new keyword or command
enum value. DIALECT.md specifies metadata, transaction refusal, publication and error semantics;
parser/profile and live engine conformance cases advance together.
Output metadata retains domain defaults and their resolved call vectors. WITH DATA keeps normal
indexed access planning; WITH NO DATA alone suppresses seek-bound evaluation. The complete name
list follows CREATE VIEW's Cohesion rule, as DIALECT.md records.
The engine reports copied-row completion counts, shares the statement grant between retained
source output and batches, and handles losing name races as duplicate/no-op. Ordinary snapshot
isolation follows the builder's single commit: snapshots before it see no rows; snapshots after it,
including those captured before catalog publication, see every row once the live catalog can bind
the table. Admission proceeds normally. DIALECT.md also records the whole-build definition lease
and statement epoch; syntax and format 26 remain unchanged.

## Repeated subquery grouping keys (#1718)

DIALECT.md records structural matching of complete scalar-subquery, EXISTS and quantified
group keys across SELECT, HAVING and ORDER BY, including identical correlations. Operators,
quantifiers, negation, scalar operands and query bodies remain significant; IN keys also compare
bodies. This is an engine binding rule; syntax and persisted representations are unchanged.

## Joined DML planning and execution (#1714, SQ-UF2)

SqlUpdateExpression.From and SqlDeleteExpression.Using retain comma items and existing relation/join
variants without adding a public construction bridge. Shared parsing and canonical source rendering
preserve SELECT behavior and DML round trips, including WITH, derived bodies and RETURNING. The
capability scan admits read-source queries and scalar SET assignments. RETURNING retains its subquery exclusion.
Visible source OLD/NEW names mask pseudo-relations. The profile now advertises UPDATE FROM and
DELETE USING; DIALECT.md records pre-write CS05068 and physical-target DELETE deduplication.
Joined execution uses target-outer predicate pushdown/costing, one materialization per CTE, and
statement unwind before WITH/subquery wrappers. Both project overviews reflect executable support.
DELETE and MERGE's top-level USING source positions recognize keyword-spelled CTE
references, including over, partition, window and natural in definitions and
qualifiers, while WITH RECURSIVE now binds under #1719. Canonical rendering delimits ordinary OLD/NEW column qualifiers
so a quoted identifier cannot become a RETURNING pseudo-relation on reparse.
Bare RETURNING * follows PostgreSQL's visible namespace expansion: target columns, then sources
in FROM/USING order with USING merges preserved and duplicate output names allowed. The engine
retains visible output ordinals separately from physical association slots; plain DML is unchanged.
Eligible source graphs now use exact search through eight sources and deterministic bounded
connected greedy growth from nine through 64 (#1629); larger graphs keep executable bound plans
without search. Identity-order predicate pushdown is eligible on equal work. The live corpus covers
the 64/65 boundary. Costs use relative tolerance 1e-12 before memory/ordinal ties, and retention
covers loop buffers as well as hash builds. The engine retains the target boundary, physical
output ordinals, parameterized-source barriers and zero additional retained-memory certificate.
DIALECT.md records the legality, work bounds and EXPLAIN evidence; parsing, profiles and persisted
syntax representations are unchanged.

## Cascade progress and deadlock diagnostics (w11 review)

DIALECT.md records the per-statement bound of three cascade lock refusals: two releases,
then normal queued waits retaining closure grants and deadlock detection. Hard deadlocks
carry CS04065 mapped to 40P01; explicit victim rollback remains caller-managed under
statement atomicity. Grammar, diagnostic transport and disk formats are unchanged.

## Parent replacement visibility (#1265)

DIALECT.md records FK probes of a replaced parent, by ObjectId across renames. Empty input,
MATCH SIMPLE null keys and input-satisfied self-keys require no parent probe; read-committed
ON CONFLICT uses refreshed probe visibility. Engine conformance cases exercise empty UPDATE,
empty INSERT SELECT and all-null FK inserts across a retained parent rewrite. Grammar, AST,
diagnostic identities and format 26 are unchanged.

## SELECT quantifiers

`SqlSelectExpression.IsDistinct` covers both DISTINCT forms. `DistinctOn` exposes the key
expressions in source order and is empty for plain DISTINCT, explicit ALL and default SELECT.
The internal constructor and read-only key list preserve this relationship.
`SqlQueryParser` reads the quantifier at the start of each SELECT body, before TOP.
`SqlExpressionRenderer` writes the key list for DISTINCT ON and omits the default ALL,
including in stored view definitions. Binding, group selection and pagination are described
in [DIALECT.md](DIALECT.md#distinct-on).

## Bounded SELECT evaluation (#1523)

DIALECT.md records early termination across stored/system, grouped, correlated,
join and set output paths, including skipped projection/HAVING errors and calls.
It also specifies input-order projection/key evaluation, the full-sort fallback
for independent volatile outputs, and qualifying-row collation preservation.
These are engine execution rules; grammar and public syntax are unchanged.

## Result encoding failures (#1651)

DIALECT records CS05045's result encoding contract. Writing statements prepare results before
commit, with DML failures rolling back only the statement. Read-only statements encode during
delivery; late failures end partial results without invalidating the connection or explicit
transaction. Both paths enforce only the per-frame header/row limit, with no aggregate cap
(size refusals correspond to SQLSTATE 54000). Transport failure remains terminal.
Parser and AST shapes are unchanged.

## Key declaration semantics (#1192)

The engine rejects repeated child or referenced key columns with CS01019; rejecting
repeated FOREIGN KEY child columns is stricter than PostgreSQL. Existing-table CREATE TABLE
IF NOT EXISTS skips key declaration validation and preserves the table. DIALECT.md records
these execution rules; parser shapes and advertised clauses are unchanged.

## Less-than followed by minus (#1647)

The shared profile leaves `RecognizeLeftArrow` disabled. `a<-1` and `a <- 1` parse as `a < -1`;
`a<--1` starts a line comment after `<` and reports the existing missing-operand syntax error.
`SqlLeftArrowConformanceTests` pins the comparison tree and error. See Database.Language DESIGN
for the PostgreSQL scanner reference and configuration contract.

## Delimited identifiers (#1235)

The shared lexer keeps `"a""b"` as one identifier token; CurrentIdentifierText decodes it to
`a"b` for every name position. Expression rendering doubles embedded quotes in ordinary and
function identifiers. Lexical completeness checks distinguish a closing quote from a final
escaped quote, so `"a""` is CS00003. Parser conformance, identifier-value and renderer round-trip
tests pin the behavior. See Database.Language DESIGN for the PostgreSQL scanner reference.
Simple column-reference spans retain the complete raw token, including delimiters and doubled
quotes. Persisted-view binding edits use those source spans, so canonical expansion replaces
the entire reference rather than leaving a suffix of the quoted name behind.

Persisted view text written by the base engine can contain adjacent delimited tokens without
whitespace: `"a""x"` formerly parsed as column `a` with alias `x`, and now names the single
identifier `a"x`. A base-created view with that stored spelling can therefore rebind differently
or fail after reopen. The unambiguous old form `"a" "x"` keeps its meaning. There is no stored-text
migration or alternate lexer; recreate an affected view with explicit whitespace or `AS`.

## MERGE syntax and binding (#1715, SQ-M1)

SqlMergeExpression retains a target, one USING relation/join item, ON, ordered
SqlMergeWhenClause values and optional RETURNING. Each clause retains its complete source span
from WHEN through its action, so CS05071 locates the unreachable clause. Match/action enums are separate;
BY TARGET's explicit spelling survives canonical round trips. MERGE adds one keyword
and one advertised clause; MATCHED, SOURCE, TARGET, DO, NOTHING and merge_action remain
contextual. The latter uses the existing function-call AST and binds only in MERGE
RETURNING, where Sql maps it to a text slot. It is not a standalone executable built-in.
Grammar requires the action set appropriate to the match kind. Unreachable clauses,
scopes, column/type validation and planning belong to Sql. DIALECT records the complete
binding, executable action, target recheck and final-state FK contracts. No persisted format changes.
USING shares UPDATE FROM's stored/system/view, aliased derived-query and supported join
sources. At the top level a source CROSS JOIN leaves ON for MERGE; ordinary FROM parsing
keeps its existing CROSS JOIN ON refusal. In direct mutation sources, VALUES relations, table functions, LATERAL,
NATURAL JOIN and aliasless derived queries retain the existing source diagnostic codes.

## INSERT conflict clauses (#1118)

SqlOnConflictClause retains inference kind, column set or constraint name, action,
assignments and optional filter. The parser supplies its EXCLUDED relation reference to
keep construction inside this assembly. ON CONFLICT adds one advertised clause; no keyword
or unsupported-vocabulary row changes. INSERT OR IGNORE/REPLACE and ON DUPLICATE KEY UPDATE
are positional capability refusals (REPLACE uses its existing function token). Inference
expressions/options, partial WHERE and DO SELECT retain named CK00001. Preflight resets
INSERT VALUES/FROM state at arbitration and names SET/WHERE subqueries ON CONFLICT DO UPDATE,
including after WITH-prefixed INSERT SELECT. RETURNING ends that scope and refuses
the EXCLUDED pseudo-relation; a visible target table or alias really named excluded masks
that refusal, as OLD/NEW do (PostgreSQL src/backend/parser/analyze.c:1269).
DIALECT specifies execution and errors.

## CREATE modifier dispatch (#1124 review)

CREATE examines the object word after modifiers before choosing the view parser.
OR REPLACE FUNCTION dispatches to the function parser. TEMP and TEMPORARY TABLE
keep their own CK00001 names. View input references are serialized from their engine bindings;
ORDER BY output aliases remain output references. DIALECT.md specifies frozen view
metadata and isolated bind failures.

## Parameters (#1102)

SQL follows the [shared parameter contract](../../Assimalign.Cohesion.Database.Language/docs/DESIGN.md#parameter-contract-1102).
The parser retains sigils in SqlParameterExpression. It links Execution's stateless
name check, with no Execution assembly dependency. Numeric names use ASCII digits only;
Unicode numeric spellings such as `$١` and `$1١` report CS00003 at the whole reference.
Malformed names report CS00003; operand `?` and `:name` use the shared supported-form message.
Trailing `?` keeps the lexical generic error. Adjacent host names in operand position bypass the
clause/capability scan even when they spell keywords such as `:union`, `:like` and `:select`; syntax parsing
reports the whole reference once. DIALECT.md and ParameterConformanceTests measure these forms.


## Fixed-length character declarations (#1437)

CHAR and CHARACTER resolve to DatabaseType.Character, distinct from VARCHAR/TEXT (String).
The parser supplies length one for bare CHAR, and explicit lengths reuse the existing shared
SqlTypeModifiers rule in every declaration and CAST. CS00005 and the common length ceiling remain
unchanged. The runtime owns padding, trimming casts and comparison; DIALECT.md specifies their
PostgreSQL anchors and the dialect differences. Schema and SDK normalization share this identity
in the [current canonical document](../../Assimalign.Cohesion.Database.Sql.Schema/docs/DESIGN.md#domains-storage-and-defaults).

The SQL front-end (area architecture: [docs/resources/Database/DESIGN.md](../../../../docs/resources/Database/DESIGN.md)
§3.3). The dialect is deliberately fundamental — basic SQL, declared precisely —
and structured to be extended without churning what exists (open/closed).

## NULL placement (#1112)

SqlOrderByColumn retains SqlNullPlacement.Default/First/Last independently of direction.
The shared rule serves query tails and aggregate inputs, using contextual lookahead so
NULLS, FIRST and LAST stay unreserved. Rendering emits explicit placement verbatim in
canonical uppercase and never supplies an omitted modifier. The tree dump and structural
query/call comparisons include placement, preserving persisted view round trips.
No profile clause or keyword is added. DIALECT.md specifies syntax, defaults and errors.

## Aggregate modifiers and string aggregation (#1115)

SQ-H2 (#1720) adds sealed SqlGroupingSetExpression leaves with ordered children and
Composite/Sets/Rollup/Cube kind. SqlSelectExpression retains GROUP BY DISTINCT;
empty composites represent (). Contextual recursive parsing shares nesting guards,
and canonical rendering preserves composite units, nested elements and DISTINCT.
GROUPING/GROUPING_ID use the existing call AST and bind to subtotal slots in Sql,
including correlated calls owned by the arguments' outer query level. Parsing retains
recursive grouping shapes; planning flattens composites/inner GROUPING SETS and
refuses GROUPING SETS inside ROLLUP/CUBE with CS00010, following PostgreSQL
parse_clause.c:2225–2235. ROLLUP/CUBE inside GROUPING SETS remains supported.
The profile adds three grouping clauses and two function names; their former four
unsupported-vocabulary rows leave. Parser, renderer and live conformance advance together.
No public construction bridge, interface, catalog format or wire format is added.

FILTER and Boolean/statistical aggregates (#1720, SQ-H1) extend this representation:
SqlFunctionCallExpression.Filter retains the optional condition, including depth and source
extent. Rendering, semantic child walks, aggregate-level correlation and persisted equality
include it. FILTER adds one named clause and nine function names join the executable profile.
Aggregate windows and their FILTER execute; window calls inside a plain aggregate's FILTER fail
with CS05076 and inside a window aggregate's FILTER with CS05077 (both 42P20). The catalog owns aggregate
admission (CS05072 for FILTER on scalar calls); a same-scope aggregate in the condition is
CS05073. Child queries bind independently. DIALECT.md also records whole aggregate-key reuse's
alias, child-query and window-expression limits, and the separate scalar-key rule for equal
window specifications or shared sort prefixes (#1763). See DIALECT.md for types, NULLs and rounding.

SqlFunctionCallExpression retains a SqlSetQuantifier and ordered input keys for every call;
the engine catalog decides which calls are aggregates. Depth measurement, rendering and
structural equality include the keys. LISTAGG WITHIN GROUP normalizes onto the same ordered
input shape, with DISTINCT accepted. ON OVERFLOW is one contextual capability refusal,
without a vocabulary entry. Explicit ALL is rendered, while execution treats it as default.
No named clause is added; the executable function profile adds STRING_AGG and LISTAGG.
The AST retains HasWithinGroupOrdering so ordinary quoted LISTAGG calls preserve their
ordering syntax through rendering and remain distinguishable for catalog-aware admission.
Special-form names render as quoted ordinary calls when a quantifier or ordering is present;
the standard EXTRACT/POSITION and niladic arms apply only without those modifiers.

Boolean search conditions (#1190) use the existing AST. Engine planning and runtime
reject non-Boolean predicates with CS02003 (42804), including upsert WHERE; NULL
retains three-valued logic. Every CASE result and COALESCE alternative in a Boolean position
must qualify, including unreachable alternatives. Valid Boolean input string literals coerce
in these positions; text columns and parameters keep their types. Non-Boolean table/domain
CHECK roots use the same CS02003 / 42804 code. The live clause corpus pins these errors.

FROM-less SELECT (#1373) retains the existing AST and grammar. The engine now uses
one implicit row for every such query, including views and nested queries; DIALECT.md
specifies filtering, aggregation and wildcard refusal. No profile count changes.

## Executable functions and vocabulary (#1103)

Column DEFAULT uses the restricted comparison/distinct expression grammar, leaving following column constraints
unconsumed (PostgreSQL gram.y:4032-4037). Parentheses, CAST and scalar calls execute; the
engine enforces variable-free definitions and volatility. NO and ACTION are contextual words.
SqlConstraintDefinition retains IsDeferrable and InitiallyDeferred. SqlTransactionExpression represents
SET CONSTRAINTS with an ordered selection of schema and constraint names or an empty selection for ALL.
Its mode and the foreign-key timing attributes use contextual words. The renderer preserves qualified
names and writes each deferrable key's initial mode after the referential actions.

The five delete actions are retained in the AST; omitted references use NoAction (#1121).
SET column lists retain CK00001. The profile and live clause corpus add exactly three clauses.

The #1120 profile executes all 42 T1 scalar names, including bare datetime values.
SUBSTRING/TRIM/POSITION normalize onto calls; NULLIF/EXTRACT remain evaluator forms.
Canonical rendering preserves the standard separators and niladic syntax. Precision
arguments retain a reusable CK00001 rejection; malformed forms use CS00003.
Function tokens share identifier/qualifier parsing, so additions preserve ordinary names.

The profile's Functions list contains only executable built-ins, including the CAST special
form. Deferred frame modes and value modifiers remain in SqlUnsupportedVocabulary and report named CK00001 diagnostics. Bare datetime forms execute and cannot bind unquoted columns.
The engine's single function-coverage guard requires a passing live case for every declaration.

`SqlLanguageProfile.RecognizedUnsupportedVocabulary` exposes a read-only snapshot of spellings
for identifier rendering and unknown-function classification. The internal position/construct
table stays internal. There is no shipped-to-shipped InternalsVisibleTo grant to reuse, so this
is the issue's approved public-profile option; no visibility grant or public internal type is added.

## DML qualifiers (#1106)

The UPDATE and DELETE dialect rows specify the same target qualifier rule as SELECT:
an alias hides the base relation name, and unknown qualifiers fail with located CS01015
before any mutation. The engine supplies relation bindings for WHERE subqueries and scalar SET children. PostgreSQL `parse_relation.c:3759`
is the reference for the hidden-name rule.

## NATURAL joins and qualified SELECT wildcards (#1792, SQ-J3)

SqlJoinClause retains IsNatural and source spans for its keywords and complete join.
SqlQualifiedStarExpression is a sealed leaf retaining the relation name, optional schema
and source span. The parser accepts NATURAL before INNER/LEFT/RIGHT/FULL, refuses NATURAL CROSS and ON/USING
combinations and keeps direct mutation sources excluded. Qualified stars parse only as
standalone SELECT targets; generic expression parsing and RETURNING retain CK00001.
The renderer round-trips both forms for binding, while CREATE VIEW stores only their
expanded forms. The natural/lateral identifier corpus confirms unchanged canonical quoting.
NATURAL, LATERAL, foreign-key timing and SET CONSTRAINTS (#1794) each have a measured clause.
The profile covers all 101 declared clauses, including SELECT ALL, SIMILAR TO and CREATE INDEX
INCLUDE. Zero-name LEFT/RIGHT retain ON TRUE. FULL retains its executable-subset refusal.
Star aliases are discarded as in PostgreSQL parse_target.c:148-152. A star followed by
a row-expression operator keeps the QualifiedStarContext CK00001 refusal. NATURAL never
consumes ON, allowing INSERT SELECT ON CONFLICT and retaining syntax errors elsewhere.

The parser and binder share the internal SqlTargetListLimits constants through the existing
Types source module. ParseSelectColumns covers every SELECT body and RETURNING list; it
caps both count and backing capacity at 1,664, reports located CS05097 before parsing entry
1,665, then resets the lexer to EOF without scanning the tail and discards the partial tree. Lexical/capability scans
run after a bounded parse, with their original diagnostic precedence and parameter refinements;
an abandoned list does not allocate scan diagnostics or retain tokens for its tail. Supported
sources cannot have zero visible columns (DIALECT records the catalog and FROM-less boundaries).

## System relation joins (#1106)

The FROM join-tree grammar accepts stored tables and registered
INFORMATION_SCHEMA/COHESION_SCHEMA sources in either position. No clause is added;
read-only diagnostics remain. INNER, LEFT and CROSS compose across N inputs (#1109). Engine binding owns source
resolution and one lazy statement catalog capture, including child plans. DIALECT.md
and the live JOIN conformance case cover system-to-system joins.

## EXPLAIN (#1104)

`SqlExplainExpression` wraps a SELECT, INSERT, UPDATE or DELETE tree, retains the source text,
and reports `SqlQueryCommandType.Explain`. The parser handles the prefix once, then uses the
ordinary statement parser and terminator check. Capability scanning classifies the wrapped
statement, including subqueries in assignments, VALUES rows and counts. DDL, transactions, nested EXPLAIN and ANALYZE receive `CK00001`. The wrapped
statement's nesting measure remains subject to the engine's existing limit. SqlClauses.Explain,
the statement corpus and the live conformance case change together; DIALECT.md is the contract.
The engine's deferred-provisioning admission walks the wrapped statement before binding, just
as it does for an ordinary data statement; an EXPLAIN cannot bypass a pending table reservation.

## Quantified comparison AST (#1718)

SqlQuantifiedComparisonExpression and SqlComparisonQuantifier retain the written
scalar operator, ANY/SOME/ALL spelling and query body. The parser admits subquery
operands after all six comparisons (including !=), preserves completed-sublink
precedence, and uses the existing subquery and expression depth accounting.
The query-operand grammar and SOME alias follow PostgreSQL
src/backend/parser/gram.y:15677-15688,17022-17024.
Rendering and tree dumps retain the whole body, including set operations.
SqlClauses.QuantifiedComparison adds one measured profile clause beside Subquery.
ANY and SOME remain contextual words and keep their canonical identifier quoting.
SqlQuantifiedArrayComparisonExpression retains an expression operand in place of a query.
SqlArraySubscriptExpression records an element access or a slice with optional bounds.
Row values retain the existing syntax refusal. Quantified subqueries in scalar-only
assignment, INSERT VALUES and count positions retain CK00001. DIALECT.md specifies
truth tables, comparison rules and materialization.

## Derived relation AST (#1113, part b)

The public `SqlRelationReference` variant set has sealed leaves for tables, derived
queries, join groups, table functions and VALUES lists. DML and DDL targets keep
`SqlTableReference`. FROM and JOIN retain the
variant directly. Derived parsing uses the existing subquery and expression depth
budgets, requires an alias, and preserves an optional column-name list. The engine
checks full output-name width and rejects blank names with CS05013 before execution.
Rendering and query depth visit every body. Derived-name classification waits for
catalog binding: only actual sibling references require LATERAL, enclosing-query
references resolve through the lexical scope chain, and unknown/hidden names retain CS01015.
Correlated and uncorrelated UPDATE/DELETE WHERE and scalar UPDATE SET children use the ordinary
subquery grammar. Direct LATERAL sources in joined mutations retain CK00001.

`SqlDerivedTableReference.IsLateral` records sibling visibility on the existing sealed
derived node. The parser recognizes the keyword in the relation grammar and parses its
body with the ordinary derived depth limits and output-name rules. An aliased join
group containing a marked member retains its written group syntax in the renderer.
LATERAL is a profile keyword. Columns and aliases named lateral keep their canonical
double quotes. An ordinary derived body that requires a sibling receives CS01073.
The diagnostic suggests LATERAL when adding it would make the reference legal. A reference across a RIGHT or FULL boundary gets CS01072. Views retain
the canonical keyword in SQL text.
Outer ordering binds derived outputs, including projection aliases and ordinals, with
the same per-key NULL placement as stored inputs (#1112). Ordering inside derived
bodies executes, including over nested derived inputs. Set-operation bodies execute through the query-body variant (#1114).

## Table function and VALUES sources

`SqlTableFunctionReference` records a call, optional output aliases, an optional record
definition and the ordinality flag. The grammar checks a copy of the lexer for a name
followed by an opening parenthesis. It reuses the scalar argument grammar and its depth
checks. Every call in a SELECT source has LATERAL visibility, so the explicit keyword
requires no additional state. An aliased join group propagates this visibility from
its members. Binding still decides which references actually cross a boundary.

Typed column definitions and output aliases have different jobs. For example,
`ROWS FROM (f() AS (i INT)) WITH ORDINALITY AS t(x,n)` defines a one-column record
and renames both output columns. Canonical rendering puts any typed list inside
the single-function ROWS FROM. A duplicate definition or a typed list attached to
the outer ordinality clause reports CS01093. The engine checks the definition
against the result during binding. See PostgreSQL 16.15
[`transformRangeFunction`](https://github.com/postgres/postgres/blob/7d3e000c5961a544302072058a1184e9a588837b/src/backend/parser/parse_clause.c#L461-L673).

`SqlValuesReference` keeps each row's expressions together with an optional alias,
leading column names and explicit LATERAL visibility. Sharing the row parser with
INSERT preserves expression syntax. This relation requires equal widths and rejects
DEFAULT. It stays a FROM item so it does not admit a standalone VALUES statement or
change any other query position. Canonical rendering preserves its parentheses.
Both leaves contribute their expressions to the SELECT depth, including inside join groups.
The names introduced by these sources fold to lower case unless delimited.

The existing FROM, VALUES and LATERAL clauses cover these sources. The spelling
`generate_series` stays an ordinary identifier. Adding its name to the lexical function
table would change canonical quoting of existing columns. The execution conformance
guard includes names from the engine's table function registry.

## Generated column grammar

After GENERATED ALWAYS AS, an opening parenthesis selects a scalar generation
expression and IDENTITY selects the sequence grammar. As in PostgreSQL 18,
an omitted kind selects VIRTUAL. `SqlColumnDefinition.GenerationExpression`
retains the expression tree for CREATE and ADD. `IsVirtual` distinguishes
virtual expressions from stored ones. The renderer spells out the kind on
ADD and preserves the optional IF EXISTS guard
on `SqlAlterDropExpressionAction`. Catalog-aware checks run in the SQL planner.

## Identity grammar (#1123)

SqlColumnDefinition.Identity retains SqlIdentityDefinition (ALWAYS/BY DEFAULT, signed start,
increment). Canonical identity syntax and the SQL Server IDENTITY(seed, increment) lexical
alias share a contextual parser; no identity word becomes globally reserved. Capability scanning
skips identity option parentheses so START WITH cannot masquerade as a CTE. The type grammar's
shared rejection rule keeps SERIAL/BIGSERIAL/SMALLSERIAL as CK00001 with an identity suggestion.
SqlClauses.Identity and the parser and live conformance corpora advance together; DIALECT.md
defines allocation, exclusions and direction-dependent generator bounds. Explicit NULL conflicts
with NOT NULL, PRIMARY KEY or IDENTITY through the common CREATE/ADD/ALTER column parser (`CS00003`, naming the
column); CREATE also checks table primary keys after reading all definitions. This follows
PostgreSQL `src/backend/parser/parse_utilcmd.c:873`. INSERT target parsing leaves a bare
OVERRIDING clause token unconsumed while explicit AS aliases retain their lexical meaning.
SERIAL spellings live in the shared rejected-type table and cannot declare domains.
The SQL engine stores the generation mode, start and increment in its internal
`SqlCatalogIdentity` independently of the parser's `SqlIdentityDefinition`.

## RIGHT and parenthesized join AST (#1525)

The profile admits RIGHT and FULL [OUTER] JOIN with ON or ordered USING columns. FULL execution uses a bounded hash operator; unsupported physical conditions fail engine binding with CS05070.
SqlJoinedTableReference preserves an unaliased parenthesized item and its constituent
namespaces. A group alias lowers to SqlDerivedTableReference over SELECT *, hiding the
constituents and retaining optional complete column-alias lists and the existing 32-level derived binding limit. Parser parenthesis guards, expression
depth, canonical rendering and the conformance corpus cover both forms. The engine keeps
written ordinals and RIGHT USING's coerced right representative while normalizing physical
children to LEFT. Direct RIGHT/FULL/grouped DML sources fail CS05069 at binding; derived SELECT
sources can contain RIGHT or FULL. FULL USING coalesces common-typed values from both inputs; qualified inputs are nullable and merged nullability conservatively combines the original inputs. No clause, keyword, format or protocol count changes.

Relation lookahead checks the token after each leading query wrapper's matching close.
An alias there starts a derived first relation inside a joined group; SELECT itself and
query continuations retain the query grammar. This follows PostgreSQL
src/backend/parser/gram.y:13938-13965,14000-14022 and applies to INNER/LEFT/RIGHT/FULL/CROSS,
including nested groups and the derived SELECT introduced by canonical group-alias rendering.

## Design intent

Decision 49a adds `SqlAlterColumnAction`, a full column-definition action:
`ALTER TABLE t ALTER COLUMN c INT NOT NULL`. It reuses column parsing, including bounds,
DEFAULT and collation, and the executor checks which changes preserve storage representation.
The public sealed SqlAlterColumnTypeAction retains the PostgreSQL TYPE/SET DATA TYPE target
and original-row USING expression (#1447). The public SqlExpressionRenderer.Render(SqlAlterTableExpression)
overload emits ALTER COLUMN ... TYPE with optional COLLATE/USING and quotes decoded domain
names when required, preserving spaces, embedded quotes and keyword names on reparse.
These are public API additions; no public interface is added. This adds no keyword or clause count: TYPE and DATA are contextual and USING
already exists. Separate typed actions
for SET/DROP DEFAULT and SET/DROP NOT NULL lower onto the existing column replacement path
(#1122); RENAME TO and RENAME [COLUMN] have their own immutable action leaves. RENAME and TO
remain contextual, and each form uses the ordinary complete-statement terminator check. Lookahead
copies the token lexer without changing parser bookkeeping. The action changes no clause count.
The SqlAlterAction constructor is private protected, closing its leaves to this assembly. Only the
named excluded forms use CK00001; unknown and incomplete actions use CS00003, including a bare
SET or ALTER c SET/DROP. SET SCHEMA is classified only when both words are present.

Parse the declared dialect into a stable, fully-typed AST that planners, catalogs,
tooling, and the SDK schema compiler can rely on. "Declared" is the operative word:
[DIALECT.md](DIALECT.md) is a contract, not aspiration — the parser, the matrix,
and the conformance corpus change together, and anything outside the matrix fails
loudly instead of half-parsing. `SqlLanguageProfile.Instance` owns the lexical keyword
and function tables and the implemented clauses. The engine catalog also binds
scalar functions that use ordinary identifier-call syntax. Recognized clauses outside that set produce the shared
`CK00001` model-specific diagnostic; `CS00002` remains the unknown-command diagnostic.

Syntax nodes cache expression depth and nesting, so changing a child list would
invalidate the checks that protect recursive walks. Each node accepts only a finished
`SqlSyntaxList<T>` and exposes it as `IReadOnlyList<T>`. The parser builds up to four
items inline and copies them into an exact-sized private array. Longer lists take
ownership of the builder's growing array and expose only its populated prefix, saving
a final copy. Finishing resets the builder. Empty lists share one instance per element
type, and an absent optional list keeps its null value.

## Why-this-not-that decisions

CREATE/DROP SCHEMA (#1030) have dedicated immutable expression leaves and clause gates;
SCHEMA dispatch precedes the historical optional-TABLE fallback. SCHEMA and AUTHORIZATION
match with IsWord and never enter keyword/unsupported-vocabulary tables, preserving persisted
identifier quoting. AUTHORIZATION and nested schema elements are precisely rejected because
SQL principals and atomic multi-statement DDL are unavailable. DROP defaults to RESTRICT;
its CASCADE gate is DropSchema, independent of the referential Cascade clause. DIALECT.md
and both the completeness and live execution corpora define the supported subset. The shared
stateless SqlNamespaceNames.Default identifies dbo. Runtime provisioning and SDK
migration SQL qualify tables using the declared namespace. Named schemas are
created before tables and dropped with RESTRICT after their tables.

SqlQueryBodyExpression is the closed base for SELECT and SqlSetOperationExpression (#1114),
with CommonTables and result-tail fields shared across both. All six query-bearing slots take
the base, and Render has a base-typed overload that persisted views use (#1124). Set operations remain a distinct
root so scalar-expression carriers and SDK migration validation keep refusing set-root injections.
A two-rung query parser follows PostgreSQL gram.y:845-846,13103-13115, keeping TOP at SELECT
head and parsing the result tail after the operator ladder. Parentheses use the existing depth
and stack guards; each left-deep set link counts as a tree level. Renderer precedence preserves
right operands at equal precedence and operands with windows. The same scalar-subquery funnel
admits set bodies once per subquery level. Redundant IN query parentheses now mean membership.
Query lookahead checks each leading wrapper at its matching close, retaining scalar value
continuations (PostgreSQL gram.y:15645,15899,15916). Refused CORRESPONDING and parenthesized
WITH skip to the caller's closing parenthesis and emit one diagnostic. Expression and set-shape
fuzz require every generated input to parse. Query lookahead stops at the parenthesis budget and retains the caller's query or value grammar,
so hostile value parentheses keep their exact diagnostic span without repeated unbounded scans.
UNION/INTERSECT/EXCEPT stay keywords; contextual CORRESPONDING adds no vocabulary row or
format bump. DIALECT.md and the conformance corpora pin these choices.

Pagination (#1107) normalizes LIMIT, FETCH and the D1 TOP lexical alias into the existing
Limit/Offset fields and count validator, with a nullable SqlLimitSyntaxKind on SELECT
so tools and conformance distinguish the syntax family. No extra plan or executor is needed.
FIRST stays contextual. Unparenthesized TOP consumes one integer or parameter, while
TOP (expression) accepts an uncorrelated scalar subquery, as do LIMIT, OFFSET and FETCH. Canonical output uses
LIMIT before OFFSET, FETCH FIRST n ROWS ONLY and TOP (n), preserving the syntax kind
rather than source trivia. FETCH consumes a primary expression or signed numeric constant,
following PostgreSQL src/backend/parser/gram.y:13674-13696; compound counts require
parentheses, which canonical rendering restores. Renderer fuzz roots and WITH bodies
generate all families, including parenthesized compound FETCH counts. INSERT, UPDATE and
DELETE TOP are recognized DML TOP exclusions with CK00001.
PERCENT and TIES are contextual unsupported entries; their identifier quoting requires
the engine format-19 gate. PostgreSQL gram.y:13537-13658 supplies the offset/fetch grammar.

WITH (#1116, #1719) uses an ordered CommonTables list on each SELECT/INSERT/
UPDATE/DELETE/MERGE root and a sealed SqlCommonTableExpression leaf. This preserves the
existing command dispatch and exposes bodies without a wrapper statement variant.
INSERT INTO ... WITH attaches the list to its SELECT source. Prefix parsing is
separate from ordinary subquery parsing, so bodies never become SUBQUERY in WITH.
The capability scan continues through the complete prefix and rejects nested,
modifying, materialization-hint and SEARCH/CYCLE forms precisely. PostgreSQL
src/backend/parser/parse_cte.c:214-229 supplies declaration-order visibility.

FROM exposes one SqlFromItem join tree per comma item (#1109), preserving JOIN precedence
and ON scopes without recovering grouping from flattened text. SqlJoinClause retains ordered
UsingColumns separately from ON. The capability pre-scan skips advertised clauses and reports
the first unadvertised construct, including deferred window forms after USING or LATERAL.
The renderer and nesting measure traverse every item and condition; catalog-aware correlation binding belongs to the engine.
The engine decides in which order the steps run; DIALECT.md defines LEFT null extension and the
common-typed merged expressions and modifier clearing for USING. Qualified SELECT wildcards expand each input's own visible columns; row-valued and qualified RETURNING uses keep CK00001. ORDER BY aliases and ordinals count visible wildcard output after USING merges.


- **Recursive descent, hand-written** — over a parser generator. The dialect is
  small, error tolerance matters more than grammar elegance, the AST is the
  product, and AOT rules out runtime-generated parsers. Keyword dispatch at the
  statement level and a precedence ladder for expressions make extension points
  obvious: a new statement kind is a new branch + partial file; a new operator is
  a new rung.
- **Error-tolerant, total parsing.** Malformed input yields a statement with
  diagnostics — never an exception. Hostile inputs are part of the conformance
  corpus. This is what lets tooling (editors, the schema compiler) reuse the
  parser on incomplete text.
- **Total parsing never means silent parsing (#1068).** A recursive-descent branch
  returns at the first token it does not understand, so `ParseCore` requires the
  statement to end at the end of the text or at one terminating `;`, for every
  statement kind. Anything left over is `CS00003` at the first unconsumed token.
  Required tokens (closing `)`, `THEN`, `END`, `BY`, `SET`, `=`, names) are
  expected, not skipped when absent. Error recovery may still substitute a
  placeholder node, such as the NULL literal for a missing expression or the `?`
  table name, but only together with an error diagnostic, so a placeholder never
  executes. Recovery leaves the offending token in place for the caller, and every
  token-anchored syntax diagnostic, the leftover check included, skips a position
  an earlier error already covers, so a mistake is reported once per position.
  Before parsing, `ParseCore` scans the tokens for lexical errors the shared lexer
  passes through as ordinary tokens: an unterminated string, quoted identifier or
  block comment (each would swallow the rest of the statement), and a character
  outside the dialect. It reports the first 256 errors one by one. One last diagnostic counts the
  others and covers their text, so the scan of a pasted binary file does not make an object per
  character (#2272). A syntax error that the grammar finds inside that text is dropped, as one at
  the position of a reported lexical error is. A `--` comment cannot swallow the next line: it
  ends at the first line terminator (LF, CR, NEL, LS or PS), not only at LF, because a clause
  hidden inside the comment token is invisible to the leftover check (#1150). A
  rejected `ALTER TABLE` action yields a bare `Alter` expression, not a
  placeholder action. `SqlStatementCompletenessTests` enforces
  the rule: every profile clause and statement kind needs a corpus form, and every
  form followed by leftover text must report an error after the form.
- **Sealed AST nodes with internal constructors.** The parser is the only
  producer; consumers pattern-match. Extending the AST is a kernel change, which
  keeps downstream planners honest (no third-party node types appearing mid-plan).
- **Positions are offsets; line/column is presentation.** Nodes carry absolute
  character offsets. Mapping offsets to line/column belongs to the tool holding
  the source text (Roslyn's model) — carrying line numbers per node would bloat
  every node for a consumer that rarely needs them. Such a tool breaks lines by
  the rule `TokenLexer.CountLineBreaks` applies (every `IsLineTerminator`
  character, CR LF once), so its lines break where the lexer ends a `--`
  comment and agree with OQL and GQL diagnostic lines. The raw statement text
  is stamped once on the root (`SqlQueryExpression.Text`) after parsing.
- **Typed literal values are normalized by the parser (#1110).** SqlLiteralText is the
  public, strict invariant grammar in Sql.Language, alongside SqlTypeNames. It uses
  spans and BCL exact readers, with no Regex or reflection. Six literal kinds carry
  canonical text: dates and times, wall-clock timestamps, offset timestamps, day-time
  intervals and uppercase binary hex. N strings use String. The existing multi-word
  type grammar resolves temporal prefixes; X/N require token adjacency. Unsupported
  valid forms (including year-month intervals) report CK00001, invalid contents
  CS00008, both at the complete literal. Canonical rendering retains typed prefixes
  so persisted-expression equivalence checks kind and value without losing type.
  A JSONB typed string lowers to SqlCastExpression over an ordinary string literal.
  The catalog renders it as CAST and the engine's JSONB conversion validates it.
  TIME and INTERVAL plain-string assignment share these readers with CAST (#1422).
  An unqualified bare signed interval number means seconds, following PostgreSQL's
  DecodeInterval default (src/backend/utils/adt/datetime.c:3625-3657). DATE and timestamp
  assignment retain SqlTemporalText's input acceptance; typed input reaches the strict readers directly.
  PostgreSQL gram.y:17806-17828 supplies the typed-string/interval split; datetime.c:3959-3977
  distinguishes date M from time M in ISO durations. X deliberately uses ISO binary semantics.
  PostgreSQL clock intervals accept explicit or implicit days and independently signed clock
  fields (datetime.c:3504-3596), with hh:mm, hh:mm:ss.fraction and mm:ss.fraction interpreted
  by DecodeTimeCommon (datetime.c:2656-2740). Hours are unbounded within TimeSpan, while
  seven fractional digits retain the dialect's 100 ns precision. SQL years-months
  (datetime.c:3669-3695) and ISO alternative dates (datetime.c:4038-4108) are recognized and
  refused as CK00001 rather than malformed CS00008. Day-time ISO P1DT2H remains executable.
- **String literal nodes carry the value, not the lexeme** — quotes stripped,
  doubled quotes unescaped — because every consumer (executor, planner, schema
  compiler) wants the value, and exactly one component (the parser) knows the
  escaping rules.
- **Delimited identifier nodes carry the identifier value.** Name consumption
  strips the surrounding double quotes for tables, schemas, aliases, columns,
  indexes and constraints. Tokens retain their quoted-identifier classification,
  so a quoted reserved word cannot become a keyword or literal. Keyword dispatch,
  literal parsing and diagnostics continue to consume raw token text. Doubled
  double quotes decode to one embedded quote; rendering escapes them the same way (#1235).
- **Type names resolve through one table.** `SqlTypeNames` is the single
  SQL-name → `DatabaseType` mapping (with the `DECIMAL(p[,s])`
  argument-is-precision rule); catalogs and the schema compiler must not grow
  their own copies. The mapping and modifier ranges live in the stateless internal shared source
  `SqlTypeModifiers`; `SqlTypeNames.TryResolve` refuses invalid modifiers and defaults an
explicit decimal precision to scale zero. SQL and Sql.Schema compile the same
source through `CohesionSharedSource`. The SDK invokes the schema compiler.
  The Semantics folder of the Types module also supplies built-in resolution, domain-name and
  automatic cast rules, the persisted expression walk and classification of literals and sequence
  references. The engine binds its table function registry and reports sequence diagnostics locally.
  A name outside the table is not this package's error (phase E3):
  an engine's type catalog may register it as a domain, so a CAST target that is not
  a built-in name parses with no resolved type and no diagnostic when it has no
  arguments (domains take none; arguments produce `CS00005`). DDL retains normalized type text
  and a built-in's resolved `DatabaseTypeInfo` in `SqlColumnDefinition.ResolvedType`;
  the engine resolves remaining domain names and reports a name it does not know. Which conversions a
  CAST may make is the engine's cast registry's question too, so every built-in type
  is a valid CAST target here.
- **Recognized clause tokens stay in the lexer tables.** `RECURSIVE` is now
  advertised for binding; window clauses are lexed and parsed for their executable
  stage, with named unsupported diagnostics for deferred FROM FIRST/LAST modifiers. Gateable
  names live in `SqlClauses`; supported names are present in `SqlLanguageProfile`,
  including OVER/WINDOW/PARTITION and NATURAL (#1792). Nested WITH and recursive
  execution retain positional capability checks. `ParseCore` scans a copy of its configured
  lexer before recursive descent and attaches the first rejected clause to the
  statement, so analyzers observe `CK00001` with the token location and the `SQL`
  surface name. An actually unknown leading command still receives `CS00002`, even
  when a later recognized token is also unsupported.

## ISO names and lexical aliases (#1108)

All three national names accept optional VARYING: NATIONAL CHAR VARYING, NATIONAL CHARACTER
VARYING and NCHAR VARYING resolve to unpadded String, like VARCHAR. Without VARYING they
resolve to padded Character, like CHAR; bare padded names default to length one, while
bare varying names are unbounded. This follows PostgreSQL src/backend/parser/gram.y:15130-15140.

CAST delegates its target grammar and validation to ParseDefinitionType, shared by column,
domain and function declarations. The grammar consumes only defined contextual continuations
(PRECISION, VARYING and time-zone suffixes), without enlarging the reserved list. The stateless
SqlTypeModifiers mapping supplies ISO names and D1 SQL Server lexical aliases to SQL.
The schema compiler recognizes built-ins to direct callers to the corresponding type verb.

MAX means unbounded only on VARCHAR, NVARCHAR and VARBINARY. NCHAR, NATIONAL CHAR and NATIONAL CHARACTER
retain #1437's padded Character identity. Every temporal precision, including 7, and INTERVAL
field qualifiers retain #1438's CK00001, because their semantics are not enforced.
BIT, SMALLDATETIME and TIME WITH TIME ZONE have CS00005 reasons
and replacements. The planner consumes resolved column types directly.

The declaration and cast parser binds one array suffix to the resolved scalar
descriptor. It consumes and discards a declared size. Nested dimensions and
unresolved element types use CK00001. `SqlArrayExpression` retains constructor
operands in source order. Binding determines the common element type or takes
it from a cast. An empty constructor without a cast raises CS02096.
The preflight scan skips complete temporal WITH TIME ZONE suffixes so they cannot become CTE
diagnostics. It walks the whole parenthesized modifier list, including malformed arguments and
nested parentheses, without validating it. Shared declaration/CAST parsing alone reports CS00005
for malformed lists; a well-formed temporal precision keeps CK00001. Canonical CAST rendering retains spaces between type-name words; parser/renderer
fixed points and persisted SQL function bodies cover these targets through reopen and the wire.

## Namespace note

Types live in `Assimalign.Cohesion.Database.Sql.Language`, matching the assembly
name (the repo rule). Earlier scaffolding used `...Database.Language.Sql`; the
rename happened before external consumers existed.

## Scalar subqueries in assignments, INSERT VALUES and counts

The scalar query grammar supplies the existing expression node in each position. Its depth
contributes to both the 32-level subquery bound and the statement expression limit. The live
profile covers 101/101 clauses. These positions share the scalar query node and vocabulary.

CHECK and DEFAULT grammar productions identify the declaration while their expression parses.
Encountering a query there reports CS01075 or CS01076 at the child before relation binding.
Domain DEFAULT keeps its unary/literal syntax. Column DEFAULT keeps its restricted expression
grammar so the parser still recognizes a following column constraint.

## Written-row projections (#1117)

The three DML nodes expose optional Returning lists. Parsing shares the SELECT list
grammar; the preflight resets VALUES/WHERE position flags on RETURNING so excluded
subqueries retain their precise name. OUTPUT, OLD/NEW and INTO are contextual IsWord
checks, preserving canonical identifier quoting and requiring no storage-format bump.
The profile advertises one new clause; DIALECT.md specifies its complete contract.
The OUTPUT alias stop applies only to INSERT and DELETE targets; UPDATE retains
its ordinary bare output alias before SET.

## Non-goals (current dialect)

CORRESPONDING, nested or data-modifying CTEs,
FROM FIRST/LAST, multiple functions in ROWS FROM, direct LATERAL mutation sources,
row-valued SET assignments, ON CONFLICT DO UPDATE subqueries,
RETURNING subqueries/OLD/NEW/INTO and cost-hint syntax.
Each is an additive dialect extension when its engine feature
lands.

## Isolation grammar (#1012)

SqlTransactionExpression carries an ordered SqlTransactionIsolationLevel list preserving all four
SQL spellings independently of the kernel mapping. Optional commas and repeated modes parse; the
renderer emits canonical BEGIN or SET TRANSACTION with comma-separated modes. Both profile clauses
have live execution cases. CS00012 identifies malformed isolation syntax. Runtime admission precedes the definition lease; outside a block SET returns success with Warning CS04071 and no default change, as documented in DIALECT. READ ONLY/READ WRITE and
[NOT] DEFERRABLE retain CK00001 naming the complete form. SERIALIZABLE parses and execution inside a transaction block refuses
it with CS04073. No reserved keywords or formats change. DIALECT records effective isolation,
early SET timing and the begin-time snapshot difference from PostgreSQL. Active savepoint
scopes refuse SET TRANSACTION with CS04074 (#1726).

| Code | Condition | SQLSTATE |
|---|---|---|
| CS00012 | Malformed or incomplete transaction isolation mode | 42601 |


## Transactions and B7 extension points

`SqlTransactionExpression` identifies `BEGIN`, `COMMIT`, and `ROLLBACK` through
`SqlQueryCommandType`. `START TRANSACTION` and `BEGIN WORK` map to Begin, `END`
and `COMMIT WORK` map to Commit, and `ROLLBACK WORK` maps to Rollback (#1125).
`WORK` is the ISO synonym of the optional `TRANSACTION` noise word after
`BEGIN`, `COMMIT`, and `ROLLBACK`; START requires TRANSACTION and END takes no
suffix. These are spellings of existing clauses (+0): no `SqlClauses` constant or
profile entry is added. START and WORK match
contextually with ordinal, case-insensitive comparisons, keeping unquoted columns
named start/work bindable and keeping the schema renderer from quoting them.
END was already a keyword; its statement dispatch leaves CASE ... END unchanged.
The executor joins subsequent statements to the session's active scope, and
disconnect aborts that transaction. The language adds no concurrency machinery.
Malformed suffixes produce `CS00003` instead of silently treating `ROLLBACK TO`
as a complete rollback. END without a transaction retains the canonical
`CS04002` message, "COMMIT requires an open transaction."

Omitting `;` on a transaction statement produces the same informational diagnostic
`CS00009` as on other statements.
A valid spelling terminated with `;` produces no diagnostics. The transaction corpus
asserts both forms rather than exempting transaction control from the common policy.

The PostgreSQL grammar maps START TRANSACTION to its start node and END to its
commit node, with WORK/TRANSACTION sharing `opt_transaction`
(`src/backend/parser/gram.y:11358-11365`, `11471-11485`, local reference clone).
The family retains CS00003 for END WORK/TRANSACTION, AND [NO] CHAIN, BEGIN TRAN or named
transactions and COMMIT PREPARED. ABORT and PREPARE TRANSACTION retain CS00002. Named
SAVEPOINT/RELEASE/ROLLBACK TO now use the normalized transaction AST (#1726). The session
continues to own one root transaction; the root base owns its lazy stack of memory-only scopes.
Isolation syntax configures that transaction before its first data statement and while no
savepoint is active.

## Constraint normalization and persistence

Column and table declarations produce `SqlConstraintDefinition` nodes with the
same shape: optional name, ordered key columns, foreign-key target and deletion
action, or a check predicate. `SqlCreateTableExpression.Constraints` contains all
constraints; column definitions also retain their own constraints so `ALTER TABLE
ADD COLUMN` carries the same information. The executor consumes the normalized
table list once. The engine rejects duplicate key columns and multiple PRIMARY KEY declarations
with CS01019 before publication; it does not merge separate declarations (#1192). `CHECK` retains both its expression tree and the predicate source
as written (`CheckExpressionText`, for tooling); the engine never persists that
source. It persists the canonical text `SqlExpressionRenderer` renders from the
tree (below), so no spelling — and no leniency an older parser had for a spelling —
reaches storage. New constraint syntax follows the DDL parser's diagnostic recovery
discipline and emits `CS00003` on malformed input.

**`UNIQUE` is a unique index, not a new compiled-schema constraint kind.** The
syntax still has a `Unique` AST kind so it can preserve the declaration and name,
but execution lowers it to the same unique catalog index used by `CREATE UNIQUE
INDEX` and `CompiledSchemaIndex(IsUnique: true)`. This keeps compiled schemas,
SQL DDL, persistence, and concurrent uniqueness enforcement on one path.
Foreign keys and checks remain constraint catalog records. `ON DELETE` accepts
CASCADE, RESTRICT, NO ACTION, SET NULL and SET DEFAULT; an omitted action is NO ACTION.
`ON UPDATE` accepts the same five actions in either order beside ON DELETE. The engine executes CASCADE/SET NULL/SET DEFAULT through the statement closure on every update path; RESTRICT is immediate and NO ACTION checks final state. Conflicting cascade assignments report CS05085.

## Canonical rendering (`SqlExpressionRenderer`)

`SqlDefaultExpression` is a parser-owned, scopeless leaf for a whole INSERT VALUES
item or UPDATE SET value (#1193); canonical rendering emits `DEFAULT`. It never enters
the scalar precedence parser as an operand. INSERT/UPDATE share a contextual value
parser which recognizes the whole-item keyword before scalar parsing. The scalar parser
rejects bare DEFAULT everywhere with CS00003; qualified field names such as `t.default`
and `t."default"` use the normal column-reference parser. Quoted identifiers, comments
and strings retain their lexical identity; no token rescan is needed.
`SqlInsertExpression.IsDefaultValues` distinguishes one all-omitted row from a missing
source, an empty VALUES list or INSERT SELECT. A column list is allowed on that form
and remains available for target-name validation. No clause or profile entry is added.
The planner maps these forms to target-column assignment instructions; catalog default
binding and execution remain in Database.Sql, with no cross-assembly visibility grant.

`SqlExpressionRenderer.Render(SqlExpression)` and `Render(SqlQueryBodyExpression)` turn
a parsed tree back into SQL text. It is the one AST-to-SQL renderer: every
definition the engine persists — CHECK predicates and literal or expression DEFAULTs,
and future view queries (#1124) — is stored as its
output (the rule is in [DIALECT.md](DIALECT.md#persisted-definitions-are-canonical)).

- **The text is a function of the tree.** Keywords upper case, single spaces,
  `<>` for inequality, comments dropped, names and literal values as the tree holds
  them. Two spellings of one predicate store the same text.
- **Parentheses follow the parser ladder and preserve conservative persisted grouping.** The
  renderer assigns each node the rung `SqlQueryParser.Expressions.cs` parses it at
  and parenthesizes an operand when its position parses a tighter rung, with
  left associativity for logical and arithmetic operators and none for comparisons.
  IS operands retain comparison parentheses and LIKE pattern/ESCAPE operands retain
  concatenation parentheses (#1111), preserving existing canonical predicate text.
  Four spellings are special because the lexer or parser folds them: a sign
  applied to a sign is parenthesized (`--` would start a comment), `+(1)` keeps its
  parentheses (`+1` is the literal `1`), `NOT` before a plain `EXISTS` is
  parenthesized (preserving its unary node rather than the compact NOT EXISTS leaf), and a call's first argument whose
  text starts with `*` but is not the star itself is parenthesized (`f((* = 1))`,
  because `f(*` is read as the `COUNT(*)` star argument).
- **Identifiers are delimited only when needed**, mirroring the lexer's identifier
  scan: a keyword, builtin function name, unsupported-vocabulary or positional word,
  or a name the lexer would not read as one word is quoted. Embedded `"` characters
  are doubled inside those delimiters. A node type the parser does not produce is
  refused with `NotSupportedException`. A called function name is bare when it is a builtin
  or a plain word, except `CAST` and the reserved window function names. A window
  expression emits its function unquoted together with OVER; an ordinary function
  node with a reserved window name retains quotes. Ranking, navigation and value
  functions require OVER at binding.
- **The invariant is tested, not assumed.** `SqlExpressionRendererTests` pins the
  canonical spelling of every form a CHECK accepts, proves that parsing the output
  yields the same tree (positions aside; a CAST target's whitespace is normalized)
  and that the output is a fixed point, and runs thousands of randomized
  expressions over the whole grammar through the same checks. WITH round trips
  compare the complete SqlTreeDump, including ordered definition names, column
  lists and bodies; generated query roots exercise WITH as well as scalar grammar.
  SEARCH and MATERIALIZED now render as quoted identifiers, including in persisted
  CHECK/DEFAULT/function text; the engine's format-16 gate prevents format-15
  canonical CHECK text from reporting provisioning drift under the new renderer.
  A parser change that
  would read stored canonical text differently fails that suite. The engine also
  re-parses each canonical text when it is first rendered and refuses to store a
  definition that does not reproduce its tree.
- **An `AND`/`OR` chain renders term by term** (#1151). Every term is rendered at
  the rung above the chain's, so a nested chain of the same operator keeps its
  parentheses. The parser merges a parenthesized chain only in first position, so
  no parsed chain holds one there, and the text is exactly what the nested binary
  form rendered: `a AND b AND c`, `a AND (b AND c)`, `(a OR b) AND c`. Definitions
  stored before chains became n-ary therefore read back to the same chain and keep
  their canonical text.
- **A tree deeper than any parser reads has no canonical text** (#1151): `Render`
  refuses a tree deeper than `SqlQueryParserOptions.MaximumExpressionNestingLimit`
  (4096) with `NotSupportedException` before walking it, because no parser would
  read the text back. That check is constant-time, and it keeps the walk's own
  recursion within the ceiling; the walk also checks the stack at every node, so a
  thread with little stack left gets `InsufficientExecutionStackException`, never an
  overflow. The text of a tree within the ceiling parses under every limit at least
  as deep as the tree, the limit of the parser that built it included.

## Parse memory limit

`SqlQueryParser` captures the positive `QueryParserOptions.ParseMemoryLimit` in bytes
(default 64 MiB) and starts a fresh allowance for each statement. The estimate models
retained x64 storage. It includes the UTF-16 source copy, a fixed root cost and token-based costs
for nodes, locations and strings. Expression and row lists charge growth in published
array capacity and any wrappers around their items, such as an ORDER BY key.
Short lists charge an exact array. Nested queries and SQL/JSON rewrites also
charge the query roots they create.

Lookahead borrows tokens. The parser accounts for any unread suffix before the
deferred checks run. The clause scan compares slices of the source and creates a
location only when it finds a diagnostic. It charges its own collections, including
the peak capacity of one stack holding two flags per open parenthesis.

A charge past the remaining allowance unwinds the grammar immediately. The caller
receives `CS05114` at the crossing token and no partial syntax tree. A nesting
refusal limits the deferred scans to the prefix before the crossing token, so
parentheses in the abandoned suffix cannot grow the stack. See the
[statement sizes and engine options](DIALECT.md#parse-memory-limit).

## Expression nesting limit (#1151)

Recursive descent recurses once per level of the text, and every consumer walks
the tree it builds recursively too. Nothing bounded either, so `1 + 1 + ...` with
200,000 terms, or 200,000 nested parentheses, overflowed the stack. .NET cannot
catch a `StackOverflowException`: the parse, or the planner or evaluator after it,
ended the process, and on the server one statement ended every session. The first
pass bounded every tree at 128 levels, counting each link of an `AND`/`OR` chain.
The owner's follow-up decision (2026-10-01) is a middle course between SQL Server
and PostgreSQL: genuine nesting counts against one documented, configurable limit
(256 by default, 32..4096), a flat `AND`/`OR` chain counts once, and the stack
checks stay as PostgreSQL's backstop. The parser reports nesting past the limit as
`CS00006`; the user-facing rule, with the comparison table, is in
[DIALECT.md](DIALECT.md#expression-nesting-limit-1151).

- **`AND` and `OR` chains are n-ary, PostgreSQL's shape.** `SqlLogicalExpression`
  holds one operator and the chain's terms in source order; `ParseLogicalChain`
  builds one for each run of the operator at its rung, so a chain of any length is
  one level of the tree and a 10,000-term predicate is three levels deep.
  A parenthesized chain of the same operator that opens a chain is
  merged into it, which is exactly what left associativity made of it before (both
  `(a AND b) AND c` and `a AND b AND c` were one left-leaning tree); one in a later
  position stays a nested node, as `a AND (b AND c)` stayed a right-nested tree. The
  n-ary tree is therefore the binary tree with each run of links collapsed, and the
  canonical text of every stored definition is unchanged. Flattening across later
  positions too, as PostgreSQL's planner does, would make `a AND (b AND c)` and its
  canonical text change shape, and would let the top-down depth count, which charges
  the nested chain's node while its terms parse, disagree with the final tree.
- **A chain costs its own terms, however it is grouped.** A chain that absorbs the
  parenthesized chain opening it extends the operand prefix through
  `SqlLogicalExpression.ExtendOperands`. A long prefix can lend its spare array
  slots to one continuation. The opening node keeps its fixed count. The parser
  tracks the deepest operand as it adds each term and passes that depth to the
  constructor, so building the node never rescans the list.
  The first n-ary pass copied the list at every merge and recomputed the depth over
  it, so `((X AND t) AND t) ... AND t` cost the length of `X` once per pair of
  parentheses: a 1.45 MB statement under the 4096 ceiling parsed in 17 s and
  allocated 9.6 GB, against 0.5 s and 81 MB for the same chain written flat, and any
  wire client could send it. `SqlExpressionDepthTests` pins the parse of a
  20,000-term chain under 4,095 merges to the allocation of the flat chain.
- **Why only `AND` and `OR`.** They are associative under three-valued logic, and
  left-to-right short-circuit visits the terms of `(a AND b) AND c` and of
  `a AND b AND c` in the same order and stops at the same term, so one node changes
  neither the result nor which faults are raised (the #1069 contract). Arithmetic is
  not: `+` over BIGINT can overflow at a different point in another grouping, and
  `-`, `/` and `%` do not associate, so every other chain keeps a node per link and
  counts per link, as SQL Server and the first pass both do.
- **Expression nesting limit.** `SqlQueryParser` accepts `SqlQueryParserOptions`.
  Its constructor validates `ExpressionNestingLimit` once and stores it in
  `_nestingLimit`. The default is 256 when the caller omits the options or the
  limit. The SQL engine passes `SqlDatabaseEngineOptions.ExpressionNestingLimit`.
- **Depth is a property of the tree.** Every `SqlExpression` carries an internal
  `Depth`, the node count of its longest path to a leaf, computed by its internal
  constructor from its children (and from `SqlSelectExpression.ExpressionDepth` for
  a subquery), so reading it is constant-time for a tree of any size. Measuring the
  tree, not the recursion, is what makes an arithmetic chain count: the parser
  builds `1 + 1 + ...` in a loop, but the result is as deep as it is long, and every
  later walker recurses through it.
- **Three checks make the bound exact.** Before the parser recurses into an operand
  that the node it is building will enclose (`ParseOperand`, and `ParseStarArgument`
  for the `*` of `COUNT(*)`), it counts that node in `_expressionDepth` and rejects
  the statement if the node and a leaf under it would already exceed the limit.
  Whenever it builds a node over an operand parsed before the node existed (each
  link of an arithmetic chain, a comparison, `IS NULL`, `BETWEEN`, `IN`, `LIKE`,
  `COLLATE`, an `AND`/`OR` chain), `Nest` adds the node's `Depth` to the enclosing
  count. An `AND`/`OR` chain is also checked at its first operator (`TryOpenChain`),
  against its first operand or the terms of the group it absorbs, so a chain that is
  already too deep is rejected before its remaining terms are parsed. Every other
  node is bounded by the checks its operands passed on the way down, so a statement
  is rejected exactly when its tree is deeper than the limit, counting subqueries,
  whose clauses parse one level below the subquery node. The first pass added the
  star of `COUNT(*)` without a check, so a call at the deepest level built a tree one
  level deeper than the limit.
- **The statement records how deep it nests.** Each check that passes also records
  the depth it saw (`Deepen`: every primary at its level, every `Nest`ed node, every
  parenthesis), and `ParseCore` stamps the greatest on the root, which
  `SqlQueryStatement.ExpressionNestingDepth` exposes. Because the checks are exact,
  a parser with any limit at least that large accepts the statement and one with a
  smaller limit rejects it, so an engine with a lower limit than the parser that
  built a typed request refuses it on that number alone, without parsing the text
  again. The parser stamps only the root, so a query it did not return as a root, a
  subquery a caller takes out of a parsed statement and wraps in a statement of its
  own, falls back to the depth of its own tree (`SqlQueryExpression.NestingDepth` is
  the greater of the stamp and `SqlSelectExpression.ExpressionDepth`; `SELECT` is the
  only query kind a statement nests). Both are cached, so the read stays
  constant-time, and the fallback is what the engine's walks recurse through: such a
  query is never parsed again, so its parentheses no longer matter.
- **Parentheses are bounded apart from the tree.** They are not nodes, so they do
  not change `Depth`, but each pair is a level of recursion, so `_parenthesisDepth`
  caps them at the limit too. Folding them into the tree count would break persisted
  definitions: the renderer parenthesizes a sign applied to a sign (`- -1` is stored
  as `-(-1)`), so stored text can carry more parentheses than the declaration did.
  It adds at most one pair per node, so the stored text nests its parentheses no
  deeper than its tree, which is the declared tree, and it always parses back.
- **Recursion is bounded by construction, not by the limit's size.** Every cycle
  through the expression rules passes `ParseOperand` (or `ParseSubquery`, which
  enters the subquery node the same way) or a parenthesis, so the parser recurses
  at most a limit's worth of node levels plus a limit's worth of parenthesis levels.
  Each entry also calls `RuntimeHelpers.TryEnsureSufficientExecutionStack`. A
  parenthesis or call level runs the whole precedence ladder, measured at about
  0.7 to 1.9 KB of stack in a release build, depending on how far the JIT has
  optimized the parser, and about 5 to 6.5 KB in a debug build. In a release build
  the deepest text the default limit accepts, 256 parentheses around 255 nested
  calls, parses on a 1 MB thread; in a debug build it needs about 3 MB, so the tests
  parse at the limit on an 8 MB thread. A higher configured limit admits text no
  default thread can recurse through. A thread with too little left reports
  `CS00007` rather than overflowing. It is a separate code from the limit's `CS00006`
  because the text is within the dialect and parses on a bigger stack; the engine
  relies on the difference to tell a thread too small for a stored definition apart
  from a damaged catalog, and reports it to clients as `CS05004`, statement too
  complex, like any other walk out of stack. Collapsing the binary rungs into one
  precedence-climbing loop would cut the cost per level, should smaller threads ever
  need to accept the deepest text the default limit admits in a debug build.
- **Scope checking belongs to binding.** The parser admits qualified and unqualified
  outer references without a post-parse correlation walk. The engine searches lexical
  scopes using catalog metadata; deep expression chains still parse within their
  configured budget on a small stack.
- **Crossing the limit abandons the statement.** The parser reports `CS00006` (or
  `CS00007`) once, consumes the rest of the text, and every rule still on the stack
  meets the end and returns. What those rules report on the way out describes the
  abandoned text, not the statement, so `ParseCore` drops every diagnostic after it and keeps
  only the statement's command type, as it does for a character outside the dialect.
  The scans that run over the whole text before parsing (lexical errors and the
  unsupported-clause preflight) are unaffected and keep their diagnostics.
  Recovering past the deep operand instead would mean parsing it, or skipping it by
  matching parentheses and `CASE ... END` without parsing; abandoning keeps the
  error single and the partial tree out of every consumer's hands.

## Unary plus

ISO unary plus is `SqlUnaryOperator.Plus`, parsed on the unary rung beside `-`.
Directly before a numeric literal the sign stays part of the literal, so `+1` and
`1` are the same tree and `ORDER BY +1` keeps its ordinal meaning; `+a`, `+(1 + 2)`
and `+@p` build a unary-plus node. Typing and evaluation belong to the engine.

Column DEFAULT uses the restricted comparison/distinct grammar, including arithmetic,
unary signs, CAST and scalar calls (#1121, #1111). Negative numeric literals retain the same unary-minus node as a scalar
expression. Compiled-schema defaults remain literal-only; DEFAULT assignment (#1193) reuses
the canonical expression and resolved calls the catalog stores.

## AOT posture

Hand-written parser over the zero-allocation `TokenLexer` ref struct; no
reflection, no grammar codegen.

## E4 grammar

SqlQueryParser.Definitions parses CREATE [OR REPLACE] FUNCTION, DROP FUNCTION with its
parameter-type signature, and CREATE/DROP DOMAIN. SqlCreateFunctionExpression.OrReplace
distinguishes a replacement request from an ordinary CREATE. Both RETURN and the single
RETURN inside BEGIN ATOMIC produce the same Body expression. The block consumes its own
semicolon, leaving END and any statement terminator distinct for completeness checks.
For RETURNS SETOF and RETURNS TABLE, the block encloses a single SELECT terminated
before END. `SqlCreateFunctionExpression.ReturnsSet` distinguishes this query from
a scalar subquery in RETURN. Both use `SqlSubqueryExpression` for the body, sharing
depth accounting, source locations and rendering. ReturnType holds the element type for
SETOF. A TABLE result exposes named `SqlFunctionParameter` entries through
`ReturnColumns`. The capability scan treats a parsed query body as a query.
A CHECK or DEFAULT still rejects a subquery at its original SELECT token.

LANGUAGE, SQL, SETOF, ORDINALITY and ATOMIC remain contextual to preserve identifier
spelling. SQL is the only language, so an explicit LANGUAGE SQL clause needs no stored flag. The two scalar body spellings
reuse scalar expression parsing, depth measurement and canonical rendering. The profile
covers 101/101 clauses. The engine binds dependencies, checks ownership and enforces
volatility and recursion rules. [DIALECT.md](DIALECT.md#sql-definitions-and-declared-scripts-e4)
specifies the accepted forms and diagnostics.
Function parameter and return type text retains identifier delimiters until the engine resolves
it, so a quoted type name's punctuation cannot be mistaken for type arguments.

The engine and Database SDK compile the stateless `shared/Scripts` module
to split a script before parsing each statement. The splitter returns ranges
in the original text so diagnostics can point into the file. It splits on
every semicolon token, including one inside a `BEGIN ATOMIC` body. The
single-statement parser can accept that form on its own.

## Declaration modifiers (#1438)

CAST and ParseDefinitionType apply SqlTypeModifiers before producing an executable statement.
The latter serves columns (CREATE, ADD and ALTER), domain bases, and function parameters and
results, with an object-specific diagnostic subject. CS00005 now covers malformed and invalid
modifiers on every type spelling, including a domain given arguments. CS00003 remains for
surrounding syntax errors. SqlTypeNames.TryResolve returns false for an unknown name or invalid
modifiers; name-only resolution still distinguishes known built-ins. The shared splitter preserves
quoted identifiers and reads at most two unsigned Int32 arguments. The schema
builder accepts built-in types through dedicated verbs and domain or enum names
through `CustomType`. DIALECT.md records the exact ranges and unbounded defaults.

`NormalizeScale` is the shared decimal default: an explicit precision with no scale means zero;
a bare decimal stays unconstrained. The compiler applies the rule to declarations,
including SDK inputs. SQL and CAST resolution use the same rule.

FLOAT(p) admission and resolution follow PostgreSQL's `gram.y:14991-15016`: 1..24 bits selects
Float32, 25..53 selects Float64, and bare FLOAT is Float64. The resolved type carries no length,
decimal precision or scale. Out-of-range FLOAT precision remains CS00005. Temporal precision
(TIME, TIMESTAMP/DATETIME, TIMESTAMPTZ and INTERVAL) is valid PostgreSQL syntax whose rounding
is not implemented here: the shared rule returns CK00001 with the modifier, and parser callers
attach the declaration or CAST target. The rule distinguishes these unsupported modifiers from
malformed argument lists, which remain CS00005. A single unsigned precision above six is also
recognized, because PostgreSQL clamps it with a warning; DIALECT.md records the difference.

The declaration parser and CAST share interval-field consumption before argument parsing.
SqlTypeModifiers owns the six fields and seven accepted X TO Y ranges, following PostgreSQL
`src/backend/parser/gram.y:15197-15267`. Only SECOND (alone or at a range's end) takes precision.
Every valid qualifier reports one CK00001 naming the declaration and complete modifier, including
forms without precision. Invalid ranges remain CS00003; malformed arguments remain CS00005 and
suppress a secondary unsupported diagnostic. Case and token trivia do not change admission.
Delimited names retain their lexical identity so a domain named `"INTERVAL DAY"` is still a domain.

## Quoted function recognition (#1103 review)

The function-call branch checks quoted names against the same recognized unsupported table
as unquoted calls. Quoted names must match the lowercase lookup spelling exactly; unquoted
names match without regard to case. Parentheses distinguish calls from quoted columns.
DIALECT documents the PostgreSQL scanner and function-lookup references and examples.

Rendering preserves accepted quoted uppercase and mixed-case window-like names with delimiters.
A lowercase quoted unsupported call retains its diagnostic and NULL recovery expression; the
renderer round-trip guarantee continues to apply to error-free parser trees. Renderer tests
cover both accepted spellings and the coded recovery of rejected spellings.

Definition-binding diagnostics remain engine-owned. DIALECT.md records CS02003 for non-Boolean
CHECK predicates and CS03301 for invalid definitions and absent DROP definitions, including
the structured carrier and span fallback.

Wire diagnostic overflow does not change parser admission or its complete in-process
carrier. The endpoint bounds delivery with an explicit CK07001 prefix/omission notice
while retaining the original failure and session; DIALECT.md records this wire behavior.

## Persisted view statements (#1124)

SqlCreateViewExpression and SqlDropViewExpression are typed CREATE/DROP nodes;
view bodies use the existing SqlQueryBodyExpression grammar, including WITH and
set operations. VIEW remains a keyword; REPLACE is accepted as its function token.
View modifiers remain contextual so persisted identifier quoting does not change.
Capability scanning treats the body after AS as a query, preserving the same
unsupported-SELECT diagnostic at declaration time. DROP VIEW RESTRICT and CASCADE
are parsed independently of the foreign-key action capability flags.
The engine's view metadata contract is documented in DIALECT: complete common type modifiers
flow through scalar alternatives and set operands, every catalog view column is nullable, and
catalog refusals retain structured diagnostics over the wire.


## SQL/JSON path execution (#1722, SQ-N2)

SqlJsonFunctionExpression retains context, path, RETURNING, wrapper, quotes and both
behavior/default operands. Canonical rendering emits effective wrapper, quotes and
behavior defaults, while preserving older vocabulary and expression spelling. Three
contextual profile clauses and parser/live conformance cases cover the functions.
The closed internal SqlJsonPath parser accepts only the owner's accessor subset and
parses constants/parameters before rows, including skipped branches. Bound nodes retain
path and output conversion; context CASE/COALESCE uses the N1 common-type resolver.
The DIALECT records every effective default and the exact PostgreSQL source anchors.

Context conversion validates the original DOM through the N1 reader, applies last-duplicate
membership and UTF-8 length/binary wildcard order during traversal, and serializes only
selected results. Pooled input and direct Unicode-escape validation keep narrow-path
allocation flat in unselected padding. JSONB paths read the canonical UTF-8 stored by the engine. Input conversion precedes error handling;
ON ERROR covers path/cardinality and result coercion only. ERROR ON EMPTY, behavior
failures, cancellation and budget failures escape. Result conversions reuse the local
cast registry, modifiers and domain checks without a new assembly boundary. $name, @name
and $1 paths use ordinary parameter names. Boolean DEFAULTs honor the selected application
cast, and JSON_VALUE uses domain coercion for JSON/JSONB domains even without CHECKs
(parse_expr.c:4727-4733; execExprInterp.c:4977-4990,5016-5035). The live corpus covers these
parameter and domain cases without a grammar or format change.

A JSON-only execution scope shares SqlStatementMetrics' existing retained-memory ledger and the
database StatementMemoryBudget. One evaluation of a path takes at most 1,000,000 visits; each
inspected member, array item and serialized item counts. Parsed paths are limited to 65,536
UTF-16 units and 256 accessors. Wildcard access recursively pushes one match at a time,
retaining only final results; strict EXISTS completes the walk to detect later errors while
retaining one result reference. Synchronous planning uses a stack-owned budget scope; JSON-only
weak statement state keeps one memory ledger through binding, costing and execution. Direct
wildcard proofs show n+1 visits and 32n result-reference bytes; lax EXISTS stops at two visits.
Cached table versions retain separate read/write JSON usage. Only plans reaching JSON
expressions or definitions activate a scope; unrelated definitions and DROP add no ordinary
query cost. Nested statements retain separate memory ledgers.

| Code | Condition |
| --- | --- |
| CS01068 | Path must be a string constant or parameter (42804) |
| CS01069 | Invalid SQL/JSON operand/default/RETURNING signature (42804) |
| CS02081 | Invalid or unsupported path before rows (42601/0A000) |
| CS02082 | Strict accessor structural error (2203A) |
| CS02083 | ERROR ON EMPTY (2203F) |
| CS02084 | JSONB input or path context number exceeds exponent, precision or scale bounds (22003) |
| CS05093 | Result cardinality or scalar-kind error (22034/2203B) |
| CS05094 | Path size, work of one evaluation, statement memory, or JSONB normalization budget (54000) |


## JSON access (#1722, SQ-N1)

The existing SqlBinaryExpression gains JsonAccess and JsonTextAccess operators at the
left-associative generic-operator rung. SQL combines the existing RightArrow token
with an immediately adjacent GreaterThan token for ->>; shared lexer/token/profile
values and keyword reservations do not change. SqlIsJsonExpression carries one operand, negation,
SqlJsonKind (default VALUE) and WithUniqueKeys. The parser consumes WITH or WITHOUT
when followed by UNIQUE, with optional KEYS. It leaves keyword reservations and the
IS precedence and nesting rules in place. Omission and WITHOUT share the same false
flag. Rendering emits WITH UNIQUE KEYS for the true flag. The modifier shares its enclosing
expression clause in the profile of 101 declared clauses.

The engine binds dedicated JSON leaves, retaining JSON/JSONB identity without widening
ordinary bound-node layouts. All scalar walkers traverse the new predicate operand,
including grouping, windows, correlation, persisted equivalence and definition checks.
The engine shares the existing CASE/COALESCE common-type path across scalar and persisted
positions (#1788), records the selector overload, and folds adjacent bound arrows over one
validated document. Alternatives convert at each boundary, with unknown literals converted
during binding even when skipped; all-unknown sets become TEXT. CS02080 covers incompatible
declared alternatives in every position. DDL binds definitions before publication; grouped
output normalization and statistical transitions retain their established contracts. DIALECT.md records unknown
literal coercion and the CS02080 declared-type mismatch refusal; the conformance corpus covers
common selectors and JSON partial predicates.
The shared reader validates complete input with strict UTF-8 and maximum depth 128;
missing/wrong-container results, JSON null and SQL NULL remain distinct. The dialect
specifies extraction, Unicode conversion and numeric/Boolean cast rules and PostgreSQL
source anchors. JSONB casts and assignments normalize to canonical UTF-8. Arrow and
path access preserve the selected canonical spelling. JSON keeps the input text.
SQL format 57 stores JSONB comparison keys in structural order. Scalar JSONB roots
return NULL for array indexes 0 and -1. PostgreSQL can index its scalar wrapper there.

Canonical rendering writes arrows and an explicit predicate kind. The binder carries
the uniqueness flag into evaluation and the planner includes it in grouping,
persisted-expression equivalence and partial-index proofs. The predicate still has
one child, so statement walks visit only the operand. With UNIQUE KEYS, a streaming
reader retains a set of decoded names for each open object, discarding the set when
that object ends. On JSONB the first byte determines the root kind and normalization
already establishes uniqueness. Views and CHECK constraints persist the explicit
modifier and restore the same predicate on reopen.

| Code | Condition |
| --- | --- |
| CS01067 | Invalid JSON access or IS JSON signature (42883) |
| CS02078 | Invalid JSON access/assignment document, encoding, Unicode conversion or depth (22032) |
| CS02079 | JSON kind cannot convert to the requested numeric/Boolean type (22023) |
| CS02080 | Incompatible declared CASE/COALESCE alternatives (42804/42846) |

The extraction oracle performs 10,240 comparisons over generated nested values,
negative/boundary indexes, wrong containers, duplicate keys and Unicode escapes.
Deterministic three-round allocation minima prove linear input-size allocation; existing
Release query/DML guards protect non-JSON paths. No reflection, JsonSerializer, public
interface, cross-assembly visibility grant or wire value type is introduced.

## Regular-expression predicates and exponentiation

The SQL parser recognizes the adjacent punctuation of `~`, `~*`, `!~` and
`!~*` at the left-associative generic operator level. Four appended members
of SqlBinaryOperator identify these forms for the engine and canonical renderer.
The shared lexer continues to expose its original tokens. Prefix `~` retains
its bitwise meaning. The SQL pattern predicate shares SqlLikeExpression's
operand, pattern, optional escape and negation fields. Its IsSimilar flag selects
SIMILAR TO syntax at the LIKE precedence level. SqlClauses.SimilarTo adds one
measured clause. The positional word SIMILAR can still name a column or table
and retains its original canonical spelling.

The power precedence level sits between multiplication and COLLATE. The parser
builds a POWER function call for each left-associated `^`, so binding, evaluation,
type inference, expression depth and persisted canonical SQL use the existing
function path. See [regular expressions](DIALECT.md#regular-expressions) for the
engine's admitted ARE and SQL patterns and scalar matching semantics.

The scalar regular-expression names use the ordinary identifier-call grammar.
The function catalog supplies their 21 overloads. Keeping the names out of the
lexical function table lets columns, aliases and migration identifiers with
these spellings retain their canonical SQL. Including `generate_series`, there are
121 measured executable function names, 115 lexical function tokens, 115 keywords
and 101 declared clauses.
The existing function-call node and renderer handle views, CHECK constraints,
defaults and partial-index predicates. SQL record-space format 40 and
compiled-schema v14 continue to read these representations.

## Integer bitwise operators (#1721, SQ-O2)

The existing binary/unary nodes carry integer bitwise operations. All binary operators
share the generic precedence level with concatenation; prefix ~ binds at that level
below addition. Canonical rendering preserves these trees, with no changed old branch
or identifier rule. SQL consumes # and adjacent shift-token pairs locally; the shared
lexer, token values and other language profiles remain unchanged. PostgreSQL anchors:
parser/gram.y:904-914,15368-15371 and include/catalog/pg_operator.dat:2274-2328.

Binding accepts SMALLINT/INTEGER/BIGINT storage types and untyped NULL. AND, OR and
XOR promote to the wider operand. Shifts take an INTEGER count (SMALLINT widens;
BIGINT is refused) and return the left operand's type, matching PostgreSQL's catalog
(include/catalog/pg_operator.dat:2286-2328; pg_cast.dat:23-24,33-36). CS02077 (42804)
refuses invalid operands and count types before rows execute. Validation walks every
CASE/COALESCE result alternative and supplied parameter, including nested wrappers.
Explicit CAST inputs and selection conditions retain their ordinary conversion rules.

An engine-owned SqlBoundBitwise leaf carries the resolved integer width through evaluation,
including domain base types. Runtime CASE/COALESCE values convert to that width before
all six operations; ordinary unary/binary nodes retain their allocation sizes. SMALLINT
shifts compute in INTEGER and truncate, so SMALLINT and INTEGER counts wrap modulo 32;
BIGINT operands use modulo 64. Right shifts are arithmetic and left-shift results wrap
without overflow diagnostics (utils/adt/int.c:1449,1511,1520; int8.c:1255). Untyped NULL
propagates NULL; two untyped NULLs default to INTEGER metadata.

Views, defaults and CHECKs round-trip through reopen. No format or wire change is
needed; 21,008 baseline canonical comparisons against 8ac5744fa are identical and
reload with identical trees. Existing canonical expressions retain their interpretation. The engine oracle
checks signed integer boundaries and every shift-count residue against independent .NET operators; all three
profile corpora pin token isolation, including GQL labels and arrows.

| Code | Condition |
| --- | --- |
| CS02077 | Invalid bitwise operand or non-INTEGER shift count (42804) |

## ILIKE and postfix CAST (#1721, SQ-O1)

ILIKE is contextual and adds IsCaseInsensitive to the existing LIKE AST, preserving the
keyword/profile counts and old identifier quoting. LIKE and ILIKE share the predicate rung,
ESCAPE operands, NULL behavior, nonassociativity and nesting guard. The matcher and effective
collation semantics are specified in DIALECT.md and the SQL engine DESIGN.

The postfix :: loop sits between ParsePrimary and unary signs; each left-associated cast
uses Nest and the same target parser as CAST, including modifiers, aliases and quoted domains.
It renders only as CAST, preserving every existing renderer precedence and canonical form.
Direct +numeric remains a literal alias only when no postfix cast follows, preserving +1
and ORDER BY +1 trees. Cast lookahead keeps +1::TEXT and + 1::TEXT at the sign rung,
so both fail with CS02003 after casting, as unary minus does; +1::INT remains 1.
Binary ILIKE follows LOWER(x) LIKE LOWER(p) with the engine's runtime ToLowerInvariant
mapping: Σ differs from ς, ſ differs from s, É matches é and ΟΣ matches οσ.
The other two collations extend PostgreSQL's nondeterministic-collation support with
case-insensitive matching under their own equality.
PostgreSQL src/backend/parser/gram.y:904-914 supplies precedence; like.c:186-221 supplies
determinism admission and lowercasing. The shared lexer is unchanged. All three language profiles
pin ::, adjacent colons and ~~* token sequences; GQL labels retain their colon grammar.
SQL consumes # and ^ in its expression grammar. No public interface,
diagnostic identity, format or wire layout is added.
Persisted-expression equality and grouping identity distinguish LIKE from ILIKE. Existing
persisted canonical text, including contextual ilike identifiers and REGCLASS casts, keeps its form.

## Distinct predicates, truth tests and LIKE ESCAPE (#1111)

Dedicated SqlDistinctExpression and SqlBooleanTestExpression nodes retain negation;
SqlTruthValue selects TRUE, FALSE or UNKNOWN. SqlLikeExpression adds an optional Escape
operand. Depth accounting, canonical rendering and the complete tree dump include every
operand. The parser uses PostgreSQL's IS/comparison/predicate/ESCAPE ladder and separates
concatenation from addition; no named clause or keyword is added. SIMILAR is recognized positionally before TO. Ordinary identifier quoting stays unchanged. ISNULL/NOTNULL are likewise
postfix capability refusals. Both list and subquery IN/NOT IN forms complete at the
closing parenthesis and can feed another predicate (gram.y:15632-15668); binary
comparison, distinct, LIKE and BETWEEN rungs still refuse chaining once at the second operator. Unary signs
bind above COLLATE (gram.y:910), and NOT EXISTS resumes the ordinary NOT operand
grammar before choosing the compact leaf. DIALECT.md specifies behavior.

The engine refreshes adjacent FK definitions before row reads and replans a changed target.
DIALECT describes CS04006 when a snapshot still requires a retired owner.

## BETWEEN SYMMETRIC is one node

`SqlBetweenExpression.IsSymmetric` says that the bounds may stand in either order. The predicate is
not a pair of range tests over the same operands, because each node of a statement has one place in
its tree. The engine finds the plan of a subquery by its node, and a form that repeated its operands
would double the work with each level it is nested in. The renderer writes the predicate as it was
read, so a stored CHECK, view or index predicate keeps its form.

## Temporal text conformance (#1422)

The shared TIME reader accepts single-digit hours, AM/PM, a trailing fractional dot and a
validated discarded zone; timestamp's clock reader remains zone-free. INTERVAL accepts implicit
days before hour units, @ and final ago. Both readers reject non-ASCII whitespace. Generated
ErrorMessages resources hold literal-reader failures. DIALECT records the bounded zone vocabulary,
TimeOnly/fraction limits, preserved CAST diagnostics and format-26/v8 fence.

## Execution diagnostic corrections (#1653)

Temporal readers live in the existing shared-source unit and report an explicit format, field-range
or interval-overflow reason. The public literal facade preserves FormatException for grammar errors
and now reports OverflowException for out-of-range calendar/clock/offset fields. SQL assignment, DEFAULT
and CAST translate the same reason into 22007, 22008 or 22015 without adding a public bridge or assembly
reference. Unknown COLLATE identifiers now reach binding (42704); unsupported collation creation
retains CK00001. DIALECT records the corrected mappings and persisted-expression span provenance.

## SELECT-only EXPLAIN ANALYZE (#1522)

SqlExplainExpression.Analyze distinguishes execution analysis from a plain nonexecuting description.
ANALYZE is contextual after EXPLAIN; standalone statistics maintenance is not introduced. The engine
accepts SELECT query bodies only for execution analysis. DIALECT.md defines candidate counts,
bounded probe estimates, budget refusals and the unchanged result shape.

## Sql diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.


The shared Types module also binds modifier-refusal templates to each consumer's own generated
resources through internal `SqlTypeModifierErrorMessages`. Unsupported type/modifier text and
codes are preserved. Numeric modifier spelling remains invariant SQL text; message templates
format with the current culture. Successful type validation adds no resource lookup.

The validation reference was rechecked in the local PostgreSQL clone: src/backend/utils/adt/varchar.c:33-57 refuses invalid modifier counts and character lengths; src/backend/parser/gram.y:14991-15016 bounds FLOAT precision. This convention change preserves Cohesion's existing validation behavior and only moves its text; no reference-engine code was copied.

## Rules audit after main cleanup

Parser nesting refusal templates use the generated ErrorMessages accessor; their existing
codes, text, limits and locations are preserved. The assembly-local Types resource binding now
lives under Internal. Private constants use repository casing and extension containers are
partial. Successful parsing adds no resource lookup or grammar change.

## Error message producers and catalog carriers

Human diagnostic context (implicit-alias recovery, token descriptions, expected delimiters and
type-declaration subjects) uses generated resources without changing any code, span or text.
The parser caches these templates in static readonly fields because expected-token descriptions
are also evaluated on successful parses; it adds no instance fields or repeated resource lookup
on that path. Canonical SQL, recognized construct names and token spellings remain data.

The dialect records CS06059/XX001 for malformed persisted SQL catalog metadata and CS06060/0A000
for unsupported metadata formats. These engine-side carrier corrections do not change grammar,
accepted storage formats or the no-upgrade policy.

## Debugger inspection

Concrete source types with explicit nonpublic instance state use a private nested DebugView
and debugger display/proxy attributes. The view is the last member in the same type file and
exposes only reviewed public/protected state through read-only properties. Exception and
EventSource types remain excluded. A type with no state to filter keeps its normal member view;
a type whose base supplies both debugger attributes inherits that view.

Inspection does not perform I/O, take lifecycle locks, mutate state, invoke application callbacks,
or materialize lazy results. The additions are debugger metadata and nested helper types; existing
instance fields, runtime operations, error identities, data formats and protocol contracts do
not change. SDK source is outside this rule's scope.

The concrete SqlQueryExpression base supplies the inherited view for its derived query
expressions. The view shows only CommandType. Text and Location are non-virtual getters
inherited from QueryExpression. Scalar-expression views expose existing syntax data without
walking depth or diagnostics enumerations. Parser inspection does not advance lexers or initialize
a language profile through its protected getter.

DISCARD ALL restores the host timeout values captured before the session's first statement.
Statement Ready carries transaction status and retained session state in two bytes; clean
returns and user-discarded sessions require no extra reset exchange. See Protocol DESIGN (#1717).
