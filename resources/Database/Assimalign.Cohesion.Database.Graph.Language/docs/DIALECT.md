# Cohesion GQL dialect

## Parse memory limit

`QueryParserOptions.ParseMemoryLimit` sets a positive byte count per statement. The default
is 64 MiB. The parser estimates the source copy, token list, tree and working collections
across all clauses. `CG05034` names the limit and marks the token that would exceed it.
The session stays usable. A parse reports at most 256 diagnostics.

The engine uses one quarter of `QueryMemoryBudget`, with a floor of 1 MiB.
Parsing and execution have separate allowances. This also applies to named scripts at start-up.

These compact ASCII statements fit at the default limit. One more value in the same form
exceeds it. The counts measure parsing only.

| Statement without a terminator | Values | Statement bytes |
|---|---:|---:|
| `RETURN [1,1,...]` | 223,681 | 447,370 |
| `RETURN ['a','a',...]` | 159,015 | 636,068 |
| `RETURN 1 IN [1,1,...]` | 223,679 | 447,371 |

## Savepoint execution conformance (#1726, XT-5)

The engine SavepointMatrixTests and client SavepointFailureWireTests extend the named-control
corpus across in-process, InMemory and TCP execution. They check failed-control policy,
incomplete-undo recovery with exact commits, live crash images, and disposal/pool return while
undo is admitted. Nested-name and statement-failure rules below are unchanged.

## Named savepoints (#1726, XT-4)

GQL accepts the SQL spellings SAVEPOINT name, RELEASE [SAVEPOINT] name and ROLLBACK [WORK | TRANSACTION] TO
[SAVEPOINT] name as Cohesion extensions to its ISO profile. Names preserve decoded identifier
spelling and compare ordinally; quoted identifiers decode doubled quotes. Canonical rendering
quotes the decoded name. The contextual grammar adds three profile clauses without adding lexer
keywords or changing ordinary query object size: a named control reuses the existing standalone
body slot. Controls are standalone and ExecutePaths refuses them as CG05001. Ordinary Graph
statement failures still abort the entire transaction and retain CG04007; ROLLBACK TO cannot
recover them, and only whole ROLLBACK recovers (owner, 2026-10-25).

Duplicate names are allowed; the newest matching scope wins. RELEASE discards the named scope
and every newer scope, retaining their effects. ROLLBACK TO undoes rows, index entries and scoped
locks after its target, discards newer scopes and keeps the target for repeated rollback. The
root transaction stays open and can continue work and commit. A matched MERGE that writes no
data remains read-only even inside a savepoint: its bookkeeping requires no journal append,
durability wait or physical undo bracket. Commands require an explicit
transaction (CK04012); an unknown name is CK04013. Successful controls return affected count zero.
Pre-canceled controls change nothing; admitted undo completes despite later cancellation.
Incomplete undo reports Faulted transaction status and CK04009 for all work except rollback to
the same or an outer retained scope, or whole ROLLBACK. Pool return rolls back and clears names.
Failed named controls use the statement error translator; incomplete undo reports CK04009 with
the translated cause and Ready E on the open connection. Offline, disposed and corruption errors
keep precedence; corruption aborts the transaction.

PostgreSQL nested-scope behavior follows the locally rechecked
src/backend/access/transam/xact.c:4426-4498,4511-4607,4620-4733. Markers remain in memory and use
the existing durable row/index operations; storage remains format 4. SavepointConformanceTests,
NamedSavepointTests and NamedSavepointWireTests are the parser, in-process and InMemory/TCP
conformance corpora. The named tests include injected undo failure, lock-wait wakeup and
counter-driven non-parallel races against root rollback/disposal; adapter tests cover copied
live crash images with and without the enclosing commit.

Indexes and constraints share a database-wide namespace. A type constraint permits NULL.
An existence constraint requires a non-null value. Each checks existing data and every
subsequent write. Dropping one leaves the others in force. SHOW PROPERTY KEYS reports
the type and required state from named constraints. Duplicate names use CG03008, conflicting rules
CG03009, invalid existing data CG03010 and an absent named drop CG01021.

### Ownership of graph definitions

`SHOW OBJECT OWNERSHIP` lists each `NODE TYPE`, `EDGE TYPE`, `INDEX` and `CONSTRAINT` once.
For objects owned by the database declaration, OWNER is `Schema` and OWNING_SCHEMA is the
database name. For other objects these columns hold `Adhoc` and NULL.

A live session can create indexes, labels and relationship types. It can add graph elements
and change the OPEN or CLOSED mode. SET can repeat an owned element unchanged. Changing or
dropping an owned element, index or constraint is refused, including a cascading drop.
A live constraint cannot restrict an owned node type through its identifying or implied
labels, or an owned edge type through its relationship type.

## Schema DDL (#1738, GQ-D2; #1249)

`ALTER CURRENT GRAPH TYPE (SET | ADD | ALTER | DROP) { ... } [CLOSED | OPEN]` changes the
database's graph type. A new type is OPEN by default. Omitting the suffix preserves the current
mode. A suffix changes the declarations and mode atomically. `ALTER CURRENT GRAPH TYPE CLOSED`
and `ALTER CURRENT GRAPH TYPE OPEN` change just the mode. Mode words are case-insensitive in
these positions and remain ordinary identifiers elsewhere. Canonical rendering places an explicit
mode after the body or directly after TYPE for a mode-only command. Node declarations are `(:Label => :Implied & Other {p :: STRING NOT NULL})`;
implied labels and property lists may be empty. Edge declarations are `(:Source)-[:TYPE => {p :: INT64}]->(:Target)`.
`IMPLIES` aliases `=>`; `TYPED` or an omitted type separator aliases `::`. Optional node variables
can name references within the same body, including forward references. Canonical rendering resolves
aliases, quotes every identifier and orders elements, implied labels and properties ordinally.
SET replaces the complete type; ADD requires new names; ALTER replaces complete existing declarations
and cannot introduce element names; unmentioned types survive. DROP selects identifying names,
using `(:Label =>)` or `()-[:TYPE =>]->()`, with optional declaration aliases. Partial and full
DROP bodies refuse with CK00001; unlike Neo4j, no full-declaration equivalence form is accepted.
An endpoint has the four forms of Cypher 25 graph types. `()` matches any node. `(:Label)`
matches a node that carries the label, and the label need not name a node type. `(:Label =>)`,
`(:Label IMPLIES)` and the variable of a node declaration in the same body, `(p)`, name a node
type that the resulting graph type must declare, or the command refuses with CG03011. A variable
with a label, `(p:Label)`, is the label form. An endpoint cannot declare implied labels or
properties, and a marker needs a label (CG00002). A variable that names no node declaration in the
body is CG03011. The catalog keeps only the label, so SHOW CURRENT GRAPH TYPE renders a node type
endpoint as `(:Label)`. A node type cannot be dropped while a remaining edge type names its label
at an endpoint, whatever form declared it (CG03011).
Empty ADD, ALTER and DROP preserve the declarations. SET {} sets an empty type. Every successful
text graph-type command reports affected count 1. An absent type differs from an empty set type.

Nodes with an identifying label require each implied label and declared scalar property rules.
Declared edges require the labels their endpoints name and declared property rules on
INSERT and the MERGE create branch. An any-node endpoint matches every node.
Relationship property SET/REMOVE checks properties; matching
MERGE rows validate only their writes. Label additions do no edge work. A label removal that breaks an incident declared edge
refuses with CG03013; only an endpoint that names the label can break.
Missing node implied labels use CG03012; property violations retain CG03003.
In OPEN mode other labels, relationship types and properties remain writable. MERGE ON CREATE
can complete required labels and properties before final validation. In OPEN mode SET/ADD/ALTER validates only new or
strengthened members through owner postings under CG05004/CG05020. An endpoint strengthens when
it changes from any node to a label or to another label; a change to any node checks nothing.
Violations use CG03010 and leave
the previous type available. Independent constraints must agree with declared scalar types (CG03009)
and cannot be altered through a graph-type command. Unlike Neo4j, SET replaces element types while
keeping independent constraints, and DEFINITION omits those constraints. Rules are checked per write
and per SET/REMOVE stage. For an otherwise matching declared edge, `REMOVE a:A DELETE r`
refuses and `DELETE r REMOVE a:A` succeeds if the resulting node meets its type's rules.
Neo4j checks at commit.

CLOSED is an opt-in Cohesion extension. At each write stage, including typed creation, writes
in CALL and either writing branch of MERGE, the following rules apply.

1. Each visible node carries at least one node type's identifying label. Removing the last
   identifying label refuses, even if a later clause would add another. Adding the new identifying
   label first can make the removal valid.
2. Each additional label belongs to the node as an identifying label or an implied label of one
   of its matching node types. Every matching type still requires its implied labels (CG03012).
3. Each node property is declared by at least one matching node type. All matching declarations
   still enforce their own scalar types and NOT NULL requirements (CG03003).
4. Each relationship has a declared edge type. Its source and target must carry the labels its
   endpoints name (CG03013). An edge type with two any-node endpoints allows its type between
   any nodes.
5. Each relationship property is declared by its edge type and satisfies its scalar type and
   NOT NULL requirements (CG03003).
6. Data writes cannot discover a label, relationship type or property key. Unknown tokens refuse
   before creation. A known token alone does not declare membership or authorize a property.
   MERGE ON CREATE may complete a new node's labels and properties before final validation.
7. DELETE and DETACH DELETE admit the removal of elements.

Under CLOSED, writes add no per-label or per-relationship-type rows to `SHOW PROPERTY KEYS`, so a database
without earlier discoveries lists only explicitly declared property definitions.
`INSERT (:A {k: null})` refuses an unknown key `k` because OPEN would discover it, while
`SET n.k = null` and `REMOVE n.k` admit an unknown key and store nothing.

A violation of the additional closed write rules raises CG03014. A failed statement rolls back
its data and token changes. Reads keep their usual results and unknown-property warnings (CG01023).
Explicit schema commands can create labels, relationship types, indexes and constraints because
they declare metadata without creating elements.

Closing checks all stored nodes and relationships against the complete proposed type while
holding the writer lock. A nonconforming element refuses with CG03010. A database that exceeds
the validation work budget (CG05004) or memory grant (CG05020) cannot be closed within those
limits. A failed close preserves both declarations and mode, so the prior writes remain
available. Reopening skips data validation. With no type set, CLOSED refuses with CG03011 and
OPEN preserves absence. A set empty CLOSED type permits no node or relationship creation.
Dropping the last element leaves an empty graph type with its mode.

While CLOSED, removing an element, property declaration or implied label validates the complete
result against stored data before publication. Other declaration changes validate new and
strengthened rules against their members. A refusal preserves the previous declarations and mode.
Any change to the CLOSED type's declarations replaces its marker, so a Snapshot transaction that predates
the change gets CG04007 on its next node or relationship create or update and can retry in a new
transaction, while ReadCommitted statements see the new type.

Inline IS KEY / IS UNIQUE, element-level IS or REQUIRE, graph-type constraint specifications,
a mode before a declaration body, ISO CREATE [CLOSED] GRAPH TYPE and CREATE GRAPH ... TYPED
remain CK00001.
Property types accept only unquoted BOOLEAN/BOOL, INT8, INT16, INT32, INT64/INTEGER/INT,
FLOAT32, FLOAT64/FLOAT, DECIMAL, STRING, VECTOR and POINT. Nonempty quoted spellings, unions and `!` nullability
suffixes refuse with CK00001, including standalone `IS :: type` constraints.
Unsupported identifier names also use CK00001; missing, numeric or punctuation type tokens use CG00002.
An empty delimited type name (`IS :: ""` or `{p :: ""}`) is CG00002, "An identifier cannot be empty."

`SHOW CURRENT GRAPH TYPE` returns DATABASE_NAME (STRING), MODE (STRING, OPEN or CLOSED), and
DEFINITION (STRING, canonical complete ALTER CURRENT GRAPH TYPE SET DDL). All columns are
non-nullable. An absent type returns no rows. A set empty type returns one row with SET {} and
the CLOSED suffix when applicable. Executing DEFINITION on an empty database reproduces its
declarations and mode. OPEN definitions omit the suffix. SHOW uses existing row framing on
InMemory and TCP. AS and YIELD variants of SHOW CURRENT GRAPH TYPE refuse with CK00001.
This three-column shape and absent state depart from Neo4j's single `specification` column and initially empty type.
Dropping the last element leaves a declared empty type. The catalog stores the mode in
format 12 and refuses other formats with CG06019 before any write. Graph entities use format 8.

Standalone commands run on the session's database:

- `CREATE INDEX [name] [IF NOT EXISTS] FOR (n:Label) ON (n.property)`;
- `CREATE TEXT INDEX [name] [IF NOT EXISTS] FOR (n:Label) ON (n.property)`;
- `CREATE FULLTEXT INDEX [name] [IF NOT EXISTS] FOR (n:A|B) ON EACH [n.title,n.body] [OPTIONS {analyzer:'simple'}]`
- `CREATE FULLTEXT INDEX [name] [IF NOT EXISTS] FOR ()-[r:R|S]-() ON EACH [r.title,r.body] [OPTIONS {analyzer:'english'}]`
- `CREATE POINT INDEX [name] [IF NOT EXISTS] FOR (n:Label) ON (n.property) [OPTIONS {cartesianMin:[x,y], cartesianMax:[x,y]}]`
- `CREATE POINT INDEX [name] [IF NOT EXISTS] FOR ()-[r:TYPE]-() ON (r.property)` with the same optional extent
- `CREATE VECTOR INDEX [name] [IF NOT EXISTS] FOR (n:Label) ON (n.property) OPTIONS {dimension: 64}`
- `CREATE VECTOR INDEX [name] [IF NOT EXISTS] FOR ()-[r:TYPE]-() ON (r.property) OPTIONS {dimension: 64, similarity: 'euclidean'}`
- `CREATE CONSTRAINT [name] [IF NOT EXISTS] FOR (n:Label) REQUIRE n.property IS NOT NULL`;
- `CREATE CONSTRAINT [name] [IF NOT EXISTS] FOR (n:Label) REQUIRE n.property IS :: type`;
- constraint relationship patterns use `FOR ()-[r:TYPE]-()` and `REQUIRE r.property`, with
  optional arrows (`()-[r:TYPE]->()`, `()<-[r:TYPE]-()`, `()<-[r:TYPE]->()`); rendering
  normalizes all forms to the undirected pattern;
- `DROP INDEX name [IF EXISTS]` and `DROP CONSTRAINT name [IF EXISTS]`;
- Cohesion definition extensions `CREATE LABEL name [IF NOT EXISTS]`,
  `CREATE RELATIONSHIP TYPE name [IF NOT EXISTS]`, and their `DROP ... [IF EXISTS]` forms.

Types are BOOLEAN (alias BOOL), INT8, INT16, INT32, INT64 (aliases INTEGER and INT),
FLOAT32, FLOAT64 (alias FLOAT), DECIMAL, STRING, VECTOR and POINT. Type rules allow absent/NULL properties;
existence rules require non-NULL. A numeric declaration determines the type stored on assignment.
These spellings follow the approved Neo4j-style DDL surface, with Cohesion's existing scalar
storage types. INTEGER/INT mean Int64 here; CAST retains its documented Int32 meaning.
UNIQUE, composite constraints, composite or relationship exact and trigram indexes, ISO CREATE GRAPH TYPE and
unsupported constraint types refuse with CK00001 naming the form. A mismatched FOR variable is CG01022.
No DDL parameters, query composition or EXPLAIN are admitted; identifiers retain ordinary quoting.

Cohesion refuses schema writes inside an explicit transaction with CG04025, including
conditional no-ops. Neo4j only forbids mixing schema and data writes in one transaction.
A refused admitted statement aborts the explicit transaction. Rollback restores session use.
Each DDL statement owns one autocommit transaction,
including token discovery, validation, physical indexes and catalog publication.

Schema statements validate GraphQueryLimits inside their admitted operation (CG08021 for
invalid limits). Owner validation scans and index backfill consume the statement work budget
(CG05004); cursor buffers and retained backfill entries share its memory budget (CG05020).
Exhaustion rolls back the rule, name reservation and every newly discovered token.

Indexes discover missing label/property tokens. Constraints discover missing label/type/property
tokens. A refused or failed creation leaves none of its new tokens. Discovered properties are
untyped metadata and remain known after dropping the last rule. No graph entity is inserted.
For exact and text indexes and constraints, IF NOT EXISTS suppresses an existing rule of the same kind with that name, or an equivalent
rule over the same owner/property/type, even with another name; a cross-kind name collision
still reports CG03008 and incompatible rules CG03009. IF EXISTS suppresses an absent drop.
A real create/drop reports affected count 1, a conditional no-op 0. Nonempty definitions
cannot be dropped (CG03003); a label used as an identifying or implied label of the current
graph type, or a declared relationship type, also refuses DROP with CG03003 even without
members. `DROP LABEL` and `DROP RELATIONSHIP TYPE` also refuse with CG03003 if a
full-text index covers the named definition and at least one other label or type.
The diagnostic names the index. Use `DROP INDEX name` first. Dropping an unused
empty definition removes its child rules and all indexes that cover only that definition.

Generated names are `index_<sha256>` or `constraint_<sha256>`, with all 64 lowercase hexadecimal
digest characters. SHA-256 hashes UTF-8 concatenated fields, each prefixed by its invariant
UTF-8 byte length and a colon: object kind (Index/Constraint), owner kind (node/relationship),
owner name, property name, and canonical type enum name (or exists). Variable names, aliases,
whitespace and IF NOT EXISTS do not affect identity. Explicit names and schema-rule lookup
remain ordinal and case-sensitive across the shared database-wide namespace.

SHOW CONSTRAINTS returns DATABASE_NAME, DEFINITION_TYPE, DEFINITION_ID, DEFINITION_NAME,
CONSTRAINT_NAME, PROPERTY_KEY, DATA_TYPE and IS_REQUIRED, ordered by label name then constraint
name, followed by relationship type name then constraint name. SHOW INDEXES includes method, element kind, analyzer, dimension and similarity as described below.

Read-only statements warn with structured CG01023 for each distinct, ordinal, statically named
entity property unknown database-wide (#1249, GQ-D3). This includes MATCH node/relationship
property-map keys and entity fields in RETURN, WHERE and ORDER BY, including aliases, lexical
collections, correlated patterns, NEXT and composite operands. A name known on any label or
relationship type, or stored by an unlabeled entity, suppresses the
warning, even when absent on the entity being read. Parenthesized and typed member accesses in
ORDER BY use the projected alias's type, including when it shadows an incoming binding. Missing map
fields, dynamic subscripts (`n[$key]` or `n['key']`) and writing statements do not warn. Values,
row counts and explicit transaction state retain their normal behavior. EXPLAIN reports these
warnings too. Each warning carries the property name and, when available, the first field-access
span; pattern map keys and unlocated typed ASTs have no span. Diagnostics are available on typed
results and through the wire Diagnostics channel. Property discovery follows the
statement snapshot and rolls back with its write; removing a value retains discovery across reopen.
Writing statements skip this analysis inside correlated reads as well as in the outer query.

SQL operator isolation (#1721): shared tokenization of ::, separated/adjacent colons and
`~~*`, `!~~*`, #, ~, &, |, << and >> is unchanged. SQL bitwise forms and postfix
casts remain outside this language's scalar grammar;
Label colons retain their existing meaning. The corpus pins :A|B, :A&B, ! and
<- / -> / <-- / --> / <-[ token boundaries, preserving label and arrow parsing.

The target is ISO/IEC 39075:2024 with the subset and extensions recorded in [DESIGN.md](DESIGN.md).
The supported-clause matrix there is authoritative. Use `INSERT` to add nodes and relationships
at the start of a statement, after another stage or inside a writing CALL. The `CREATE` keyword
introduces schema definitions and selects the `ON CREATE SET` branch of MERGE.
RETURN projects value expressions, named bindings or all bindings with `*`.

GQL retains `<-` as its incoming relationship arrow (#1647), enabled explicitly by its
language profile. `<-[r]-` and `<-` are incoming; `<-[r]->` and `<->` are left-or-right;
`-[r]->` and `->` are outgoing. `GqlLeftArrowConformanceTests` pins these forms.

Double-quoted identifiers double an embedded `"`: `"a""b"` names `a"b` in variables,
labels, relationship types, property keys and aliases. Rendered label expressions and
source-free projection names use the same escape. A missing closing quote is CG00003.
Catalog metadata must fit one 8,092-byte encoded record. An oversized definition
fails with CG02009 and preserves the session (#1235). The labels and properties of a node, and
the type and properties of an edge, may take 16 MiB together.

### Numeric store assignment

Graph types and named constraints use store assignment for numbers
(ISO/IEC 39075, 22.10). Neo4j property type constraints check the supplied type without
converting the value. In Cohesion, INSERT, SET, MERGE and typed data methods store a number in
its declared type. Adding a label applies its rules to the node's properties.
Later stages and RETURN see the assigned value. Assigning the same stored value counts no change.
All declarations on the entity must agree.

An integer target requires a whole number in range, including for INT8 and INT16.
FLOAT32 and FLOAT64 round to the nearest representable value. Overflow to infinity and
rounding a nonzero number to zero fail. DECIMAL takes an integer exactly and takes a
floating number's shortest round-trip text exactly. For example, assigning `19.99` to
DECIMAL stores the decimal value 19.99. Strings never become numbers on assignment.

Undeclared properties and numbers that already satisfy their declaration retain their
runtime types. A byte satisfies INT16, UInt16 satisfies INT32, UInt32 satisfies INT64
and UInt64 satisfies DECIMAL. GraphValueCodec preserves unsigned runtime types on the wire.

MERGE assigns the pattern values using its labels or relationship type before matching
or creating. MATCH and WHERE compare exact values. To find a stored DECIMAL 19.99, use
`WHERE n.price = CAST(19.99 AS DECIMAL)` or pass a decimal parameter. The FLOAT64
literal `19.99` compares unequal.

Declaring or changing a numeric rule assigns existing values in the same transaction.
If any value fails to fit or another rule conflicts, the statement changes neither
the schema nor the data.

## Storage integrity errors (#1160)

Opening a database in use fails immediately with `CK06008`.
Only process-crash tests retry a sharing or lock conflict, with a 30-second guard (#1713).

A read that detects storage corruption fails with `CK06003`, naming the database and
page and recommending a verified backup. It never succeeds with the damaged data omitted.
The error is an execution failure over the wire; the connection remains usable. A
legitimately reclaimed location retains its existing absence semantics. The engine's
storage-integrity conformance tests cover corrupted media through the executing language.

Malformed catalog records and ordinary index/storage failures report `CG06006`.
Catalog write conflicts abort with `CG04007`; disposal during execution or at the wire
statement's lifetime guard reports `CG09019`. These are ExecutionFailure responses and
leave the wire session ready. An aborted explicit transaction requires rollback before
further statements. The engine's `GraphEngineFailureWireTests` supplies the fault corpus.

## Composite queries: UNION, EXCEPT, INTERSECT and OTHERWISE

`query UNION query` removes structurally equal rows; `query UNION ALL query` preserves all
occurrences. Equality is the same as RETURN DISTINCT, including NULLs, numeric equivalence,
list order, map entries, entity identities and ordered path identities. Chains associate left;
parentheses group operands as a Cohesion extension. Every conjunction binds more tightly than NEXT:
`RETURN 1 AS x UNION ALL RETURN 2 AS x NEXT RETURN x*10 AS x` returns 10 and 20.
NEXT inside a parenthesized operand stays within that group. Each NEXT segment may itself be a
composite; its operands receive the preceding segment's complete projected binding table.
WITH remains local to its operand.
Each operand starts with an isolated copy of the NEXT segment's incoming scope, must be read-only (CG05029), and must return matching
case-sensitive column names/order/count (CG01020) and compatible shapes (CG02017). Numeric kinds
are compatible and NULL accepts any kind. Proven kinds are checked before execution, unknown kinds
when rows arrive. Collection contents retain the existing heterogeneous value contract. Mixing
UNION and UNION ALL, including inside groups, is CG00016; a missing operand is CG00015.

ORDER BY and OFFSET/SKIP/LIMIT apply to the RETURN of their operand. A tail after the last RETURN
pages only that operand. A suffix after a grouped composite is CK00001; no global composite page
is admitted. UNION's default is distinct; explicit UNION DISTINCT is accepted and renders as UNION.
UNION and UNION DISTINCT may mix; either mixed with UNION ALL is CG00016, even across other
conjunctions or groups. EXCEPT and INTERSECT default to DISTINCT; explicit DISTINCT renders as
the bare operator. ALL uses multiset counts under the same structural row equality:

| Operator | Copies of a row with left count m and right count n |
| --- | --- |
| EXCEPT / EXCEPT DISTINCT | 1 when m > 0 and n = 0, otherwise 0 |
| EXCEPT ALL | max(m - n, 0) |
| INTERSECT / INTERSECT DISTINCT | 1 when m > 0 and n > 0, otherwise 0 |
| INTERSECT ALL | min(m, n) |

EXCEPT/INTERSECT keep eligible occurrences from the start of the left result, preserving their
original values and relative order; DISTINCT keeps the first representative. They read the left
operand before the right and validate runtime shapes on both, even when the result is provably
empty. No result escapes before completion. OTHERWISE returns the entire left result, including
duplicates and NULL rows, when it contains any row. Only an empty left result evaluates the right;
a left error propagates. This whole-result, lazy fallback is a Cohesion contract with no Neo4j
precedent. Both operands are still planned and statically admitted. OTHERWISE has no quantifier.

ISO GQL's composite-expression grammar puts UNION, EXCEPT, INTERSECT and OTHERWISE at the same
precedence, left-associative; it admits mixed conjunctions with a local quantifier on each set
operator. For example, A OTHERWISE B UNION ALL C means (A OTHERWISE B) UNION ALL C, and
A UNION B INTERSECT C means (A UNION B) INTERSECT C. Parentheses change that tree.
EXCEPT/INTERSECT DISTINCT and ALL may mix; the retained UNION-mode refusal above is a Cohesion
restriction following the owner decision and Neo4j. The language DESIGN cites the grammar evidence.

Every operand is planned and statically wire-admitted before any operand executes. All read one
statement snapshot and share work/memory limits and cancellation. UNION distinct state is charged
to that budget (CG05030); EXCEPT/INTERSECT retained frames, rows and hash counts use CG05032.
Every hash visit and every row forwarded through UNION ALL or OTHERWISE consumes work at each
visited operator in a mixed tree, including visits that discard duplicates. Output/operand memory
and work retain CG05020/CG05004. UNION ALL has no
distinct table or intermediate materialized operand result. Final results materialize under the
existing API contract. Column names come from the first operand. Types widen across every
operand's numeric kinds, NULL is neutral, and dynamic values use the existing unknown type.
Nullability covers skipped branches too; unresolved static nullability is conservatively nullable.
This reconciliation includes a composite ending a NEXT chain. Carried path variables retain their
path kind in every operand; path member access is CG03003 before reading data. Quoted display
names bind later references and star by their decoded variable names.
Value encoding accounts for values from all operands. EXPLAIN retains grouping and shows every operand and its
correlated subplans. The Execute gate for entity columns is checked for every operand, including
empty ones, before execution.

## Inline CALL subqueries (#1807, GQ-N1 and GQ-N2)

[OPTIONAL] CALL [(a, b) | (*) | ()] { query } runs its body once for each incoming row, in input order.
A body may use MATCH, INSERT, MERGE, SET, REMOVE and DELETE. A body without a final RETURN must write. An omitted scope imports nothing; () explicitly imports nothing; (*) imports
all current bindings; a name list imports exactly those names. Imports retain their binding kinds
and remain visible across inner WITH, NEXT and composite boundaries. Inner declarations stay
inside the call. Returned bare variables or aliased expressions add bindings to the outer row;
computed results require aliases (CG05001). Every returned name, including RETURN * expansions,
must be absent from the outer scope (CG01024), even when it names an import. This strict rule
follows the owner requirement rather than Neo4j's exemption for imported star results.
RETURN * still expands imports after an inner WITH, so a body with imports conservatively
refuses that form with CG01024 even when WITH projects only local names.

For omitted scopes only, a leading importing WITH translates to a scope clause when it contains
only bare variables without aliases, or star, and no DISTINCT, GROUP BY, ORDER BY, paging or
WHERE. Explicit ALL is harmless. After the importing WITH, no later WITH, NEXT or composite
stage may occur: its scope lifetime must map exactly to one scope clause. Composite operands
must import the same set (order may differ); otherwise the translation is CK00001. With an
explicit scope, WITH is an ordinary inner projection. Imports cannot be rebound (CG03003);
a missing import is CG05001. Variables
introduced inside one invocation cannot escape except through its final RETURN.

The existing read-only UNION, EXCEPT, INTERSECT, OTHERWISE and NEXT rules apply inside the
braces, including validation of operands that will be empty or skipped. A returning CALL joins every result
row; zero results remove the input row. OPTIONAL CALL instead emits exactly one row with NULL
for each returned binding when the invocation is empty; an existing NULL result is a real row.
Empty outer input invokes nothing. Inner grouping, DISTINCT, ordering and paging apply separately
to each invocation. A returning CALL cannot conclude the enclosing query by itself (CG05001);
existing RETURN or mutation conclusions apply. Uncorrelated bodies are
also evaluated per input row, without caching.

The inner query shares the GraphOperation, snapshot, parameters, transaction clock, cancellation,
physical-work budget and retained-memory budget. Each invocation and emitted CALL row consumes
one work unit in addition to its inner operators. Borrowed arguments/results, grouping state,
composite state and cursors release their grants on completion, early exit, refusal or cancellation.
EXPLAIN uses Apply or OptionalApply for a read-only returning body, WriteApply or OptionalWriteApply
for a writing returning body, and UnitApply for a unit. Each operator describes its inner plan.
A read-only body can follow an outer write and sees that statement's update overlay.

A unit subquery has no final RETURN and contains a data-modifying clause, directly or in a nested
CALL. A nonempty body that ends in WITH, or has neither a write nor a final RETURN, fails with
CG00002 at its final clause. A write may be followed by MATCH. A unit executes its entire body and passes the incoming row
on exactly once, even when the body produces zero or many matches. A terminal unit CALL has
no result columns or rows. OPTIONAL adds no rows to a unit call and reports warning CG01025.
The affected count sums creations, deletions and each invocation's distinct surviving changes
to pre-existing entities. Repeated no-op updates contribute zero. An empty block is CK00001.

Before a writing CALL, the executor finishes reading its outer input. It runs each invocation to
completion in input order. A later invocation can match earlier creations, sees current properties
and skips deleted entities. A row or import, including CALL (*), may carry a deleted node or
relationship directly or inside lists, maps and paths. DELETE and DETACH DELETE of an already
deleted entity succeed and add zero to the affected count, including after a detach removed an edge.
IS NULL and equality use identity or nullness. COUNT, COLLECT and list size can consume such values.
Reading a deleted entity's properties or labels, updating it with SET or REMOVE, using it as a
MATCH anchor or an INSERT or MERGE endpoint, or delivering it anywhere in a statement result
fails the whole statement with CG03003. The diagnostic identifies the clause or expression and
says the entity was deleted earlier in this statement.

Inside the body, each stage consumes the complete table from the
previous stage. A final RETURN can therefore read what the invocation just wrote. Nested CALLs
share the same statement and can write. A composite operand containing a writing CALL fails
during planning with CG05033. EXISTS and pattern comprehensions accept pattern expressions only.
COUNT and COLLECT do not accept general query bodies. Named procedures, FOREACH and CALL ...
IN TRANSACTIONS retain CK00001.

Behavior consulted, no code copied, relative to C:/Source/repos/neo4j/neo4j:
community/cypher/interpreted-runtime/src/main/scala/org/neo4j/cypher/internal/runtime/interpreted/pipes/DeletePipe.scala:74-82
checks whether a node or relationship was already deleted in this transaction before issuing its delete, including detach.
community/cypher/front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/Clause.scala:2501-2530,2663-2750
checks isolated imported scope and outer output collisions;
community/cypher/front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/Query.scala:698-711
requires a returning subquery to be followed by a concluding clause.
community/cypher/front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/Query.scala:876-911
refuses rebinding scope-clause imports;
community/cypher/front-end/frontend-tests/src/test/scala/org/neo4j/cypher/internal/frontend/ScopeTreeTest.scala:307-320
and scoping/checker/GQL_42N44_InaccessibleVariableTest.scala:66-73 in that same frontend directory
pin scope-clause import persistence across WITH.
scoping/checker/GQL_42N62_VariableNotDefinedTest.scala:89-99,858-868 in that directory
pins the different lifetime and permitted rebinding of legacy importing WITH.
The Cypher 25 grammar is
community/cypher/front-end/parser/v25/parser/src/main/antlr4/org/neo4j/cypher/internal/parser/v25/Cypher25Parser.g4:320-357.
ISO GQL inline-call clause numbers remain unverified; this is no claim of full ISO conformance.

## EXISTS and NOT EXISTS

EXISTS { MATCH pattern [WHERE predicate] ... } and EXISTS { pattern [, pattern] [WHERE predicate] }
return TRUE on the first inner row and FALSE on no rows. NOT EXISTS negates that Boolean.
Explicit blocks permit the same successive MATCH and OPTIONAL MATCH clauses as an outer query.
Outer variables, enclosing EXISTS locals and list iterators correlate; new inner names do not
escape. A NULL outer entity in a pattern position matches nothing. Inner reads share the
statement snapshot, own writes, cancellation and work/memory budgets. EXISTS is available in
WHERE, CASE, projections, ORDER BY, comprehensions and list predicates.

Full query bodies (RETURN, WITH, NEXT, UNION, CALL, ordering, paging and writes), parenthesized
EXISTS, COUNT/COLLECT blocks and bare pattern predicates are CK00001. `(n.total) - [5, 6][0]` is
no pattern: it subtracts an element of a list. Empty/unbraced EXISTS
uses CG00013; incompatible static/runtime pattern arguments use CG01019/CG02016. A malformed
hand-built body or absent bound subplan uses CG05027. EXPLAIN includes SemiApply/AntiSemiApply,
the inner plan and correlated names. These scalar results use existing InMemory/TCP framing.

## MATCH and OPTIONAL MATCH

MATCH and OPTIONAL MATCH clauses execute in source order. Each WHERE belongs to its own
clause and may reference variables introduced by that clause or earlier ones. MATCH keeps
matching rows; OPTIONAL MATCH also keeps each unmatched input row, preserving earlier bindings
and binding every newly declared node, relationship and named path to NULL. Its WHERE filters
inside that optional match. A leading optional starts from one empty binding, so an empty match
returns one all-null row. Comma-separated paths belong to one clause and succeed or null-extend
together. The mode defaults to TRAIL and uniqueness is per path, including every quantified repetition; another comma-separated
path or a later clause may reuse a relationship. This differs from Neo4j's clause-wide uniqueness.

Quantified relationships accept ISO `->{m,n}`, `{m}`, `{m,}`, `{,n}`, `{,}`, `->+` and `->*` in every
supported direction, and Cypher `-[r:T*m..n]->` before the property map. Bracketed `*` and `*..n`
start at 1; ISO postfix `*` and `{,n}` start at 0. Cypher `[*0]` is a zero-length path; ISO `{0}`
is CG00002. Parenthesized bodies repeat as a unit: `(a) ((x)-[:T]->(y)){2} (b)`, with adjoining
iteration endpoints constrained together. Zero repetitions test both outer nodes on the same node;
unknown inner names warn without removing that row. A bare nullable subpath also anchors on one
graph node, unlike Neo4j. Mixing Cypher lengths and ISO subpaths in one clause is accepted.

The sum of upper bounds, or lower bounds for unbounded segments, times body hop counts is at most
64 (CG00005 for text, CG05001 for direct ASTs). Unbounded segments use implicit trails, a deliberate
ISO deviation from the requirement for a mode/selector. An eligible 65th relationship after type
and direction, bound-identity and own-property filtering raises CG05004; endpoint predicates do not hide a visited 65th hop. An unordered read LIMIT may stop before visiting that branch (D4). The
256 MiB default retained-memory and 1,000,000-unit physical-work budgets also apply. Results materialize before wire output.

Variables inside quantifiers are lists in source order, including under RETURN * and WITH *.
FOR/UNWIND preserve the singleton entity kind; list expressions and aggregates can consume them.
Using a group as a singleton, accessing `r.w`, deleting the list, or referencing a group in a map
inside a repeated segment is CG03003. Execute returns a group as a list of its nodes or
relationships. Group provenance survives result-preserving
expressions and container access. A full named path crosses Execute inside a list or map and
ExecutePaths as itself.

Node and INSERT quantifiers are CG00002. Questioned paths after an edge or subpath,
subpath assignments and nested quantifiers remain named CK00001. Inline WHERE follows the selector execution contract below. Outer path modes execute (#1733 below). A touching `--` after `}`, `+`, `*` or a subpath's `)` is CG00008.
Subpath parsing uses CG00009 on stack exhaustion, with no separate text nesting cap; direct AST
nesting beyond 128, cycles and repeated path instances in one walk are CG05001.

A NULL binding in a later pattern matches nothing. A property map in MATCH compares as `=` does:
`(n {p: NULL})`, or a parameter or row value that is NULL, matches nothing, not even an element that
stores an explicit NULL. Use `WHERE n.p IS NULL` for those. Property access, labeled predicates and
ordinary comparisons over NULL yield NULL/UNKNOWN; IS NULL is TRUE. RETURN expressions and
DISTINCT reuse the existing exact numeric and NULL rules. DELETE ignores NULL and counts only
entities actually deleted. INSERT with a NULL endpoint fails with CG03003 and rolls back.
Unknown optional labels/types yield NULL bindings and read-only CG01010/CG01011 warnings.

ExecutePaths rejects a projected variable bound only by optional clauses with CG05001 while
planning, even when every row would match. A mandatory binding remains projectable. Scalar
Execute already represents NULL without a wire change. EXPLAIN describes ordered clause joins
and optional filters/null extension. ISO `OPTIONAL { ... }` and `OPTIONAL ( ... )` block operands
remain recognized but outside T1 (CK00001 naming OPTIONAL BLOCK OPERAND). MANDATORY MATCH
remains CK00001. MATCH after INSERT or DELETE is a supported linear stage.

## Path modes (#1733)

Write `MATCH [p =] (WALK | TRAIL | SIMPLE | ACYCLIC) [PATH | PATHS] <path>`; the mode
and optional PATH/PATHS follow any path assignment. For example,
`MATCH p = WALK (a)->{1,3}(b) RETURN p`. An omitted mode defaults to TRAIL.

| Mode | Reuse within one complete path |
| --- | --- |
| WALK | Nodes and relationships may repeat; unbounded quantifiers require a selector and its search budgets |
| TRAIL | Relationships cannot repeat; nodes may repeat |
| SIMPLE | Nodes cannot repeat except the final node closing onto the first |
| ACYCLIC | Nodes cannot repeat |

SIMPLE admits a self-loop and an out-and-back over the same relationship, then stops at closure.
All modes allow zero hops. The same mode covers all fixed edges, quantified segments and
parenthesized groups, independently of the chosen index anchor. Each comma-separated path may
choose its own mode and reuse identities from another path. Mode words stay legal identifiers.
An explicit mode or selector inside a parenthesized/quantified subpath is CK00001. Unbounded
WALK without a selector (including `+`, `*`, `{m,}`, `{,}` and Cypher open upper bounds) is CK00001 even with LIMIT.
Selectors execute under the search budgets below. INSERT modes are CG00002; malformed direct AST mode
values and insertion modes are CG05001. The existing 64-hop, memory, work and cancellation
contracts still apply; WALK never silently becomes TRAIL. EXPLAIN shows the resolved mode.

## Path selectors (#1734)

`MATCH [p =] <selector> [mode] [PATH | PATHS] [GROUP | GROUPS] <path>` parses and
executes the selector surface. GROUP/GROUPS applies only to counted SHORTEST; k is an explicit
positive Int64 literal. The mode defaults to TRAIL. Counts that are missing, signed, zero,
non-integer, parameters or overflow are CG00011. Counted ANY, including parameter counts,
remains CK00001 at the complete prefix.

`GqlPathPattern.ToString()` renders the complete semantic path, including its assignment,
selector, mode, canonical PATH/GROUPS prefix, labels, property constraints, inline WHERE
and quantifiers. Reparsing preserves the path AST after source locations are normalized.

| Selector | Selection for each ordered endpoint pair and incoming binding |
| --- | --- |
| ANY | One admissible path in stable identity order |
| ALL | Every admissible path |
| ANY SHORTEST | One path of minimum hop count |
| ALL SHORTEST | Every path of minimum hop count; SHORTEST 1 GROUPS |
| SHORTEST k [PATHS] | Up to k paths ordered by length, then identity |
| SHORTEST k GROUPS | Every path at up to k distinct shortest lengths |

Stable identity order compares the complete relationship-identity sequence lexicographically
from start to end, then the node-identity sequence. This extends SP1's deterministic tie rule
and is stronger than Neo4j's arbitrary ties. Anonymous or bound endpoints, equal endpoints,
zero hops, cycles and quantified bodies keep that same partition. All four path modes execute, including selected unbounded WALK; path histories and output share the accounted
statement memory ceiling separately from the simple vertex-visited shortest API.

Node/edge label and property constraints and inline WHERE predicates stay inside search.
A WHERE inside parenthesized path syntax also stays inside search. The ordinary MATCH WHERE
runs after selection, before OPTIONAL null extension; FILTER/later WITH predicates remain
downstream. For example, `MATCH p = ANY SHORTEST ((a)-[r:T WHERE r.w>0]->*(b) WHERE a.k<>b.k) WHERE path_length(p)>2 RETURN p`
searches only qualifying paths, selects by endpoint pair, then tests the selected length.
Predicates in a quantified body see its singleton variables; outside it they are group lists.
Search prefilters, with or without an explicit selector, may use their own path's variables and bindings entering MATCH.
A reference to a variable introduced only by a peer path in that MATCH is CG01016, located
at the reference; declaring that peer before the selected path does not make it visible.

EXPLAIN exposes SelectPaths, PathSearch, ElementPrefilter, PathPrefilter and PostFilter,
including the count unit, partition, mode, order and configured work/state/output ceilings.
Selectors and inline predicates execute in process and over InMemory/TCP with the existing
CG05004 work/64-hop and CG05020 retained-memory refusals. No partial selection is returned on
exhaustion. ANY SHORTEST and SHORTEST k stop at their path quota, including within a tie.
Every end of one start shares the search of a shortest selector, unless a hop reads a variable of
the end. Longer lengths retain mode histories and respect quantifier minimums. A predicate on the
path, or a hop that reads a variable of another hop, needs whole paths: each endpoint pair then has
its own search. ALL SHORTEST and counted length groups must finish the
complete selected tie group and can refuse combinatorial output. ANY stops only
when no lower identity prefix can improve its witness. An unbounded WALK with infinitely many
lexicographically improving cyclic paths can exhaust the backstop even for ANY; ALL similarly
refuses unbounded output. Disconnected pairs return no path. Multiple quantifier decompositions
of the same physical path count once; the first source-ordered decomposition supplies group
bindings. EXPLAIN uses the source boundary and includes pairs/states/candidates/selected counters
when described with an execution budget. PATH SELECTOR is advertised in the executable profile.
No storage or wire format changes are required.

## Adjacency work and EXPLAIN (#1532)

Fixed and quantified hops select relationship direction and catalog type IDs before candidate
expansion, including Boolean type expressions and statement-local INSERT edges. A self-loop
matches once in an either-direction hop. Safe relationship and endpoint constraints precede
viable descent; deferred predicates retain their final checks. Physical work counts anchor
candidates plus selected visible relationships and retains its 1,000,000 safety cap even for
dead ends. CG05004 includes actual physical and viable totals when that cap is exceeded;
The 64-hop path limit remains. #1533 replaces the fixed binding count with a 256 MiB default retained-memory budget (CG05020); explicit engine ceilings and lower request limits are supported.
Incident ranges are read incrementally with cancellation, merging type/direction streams in
relationship identity order. Reaching the expansion cap closes every active parent cursor;
only bounded index batches and one decoded head per selected range are prefetched (#1542).

EXPLAIN Expand details include adjacency=(node,direction,type_id,relationship), effective
seek_direction, type_filter, physical=visited_candidates, viable=accepted_hops and
physical_limit=1000000. These describe counting rules; EXPLAIN executes no hops and has no
runtime totals. The engine's GqlProfileExecutionTests EXPLAIN corpus pins this description.

## MERGE (#1735)

`MERGE path (ON (CREATE | MATCH) SET ...)*` matches the complete fixed path for
each incoming row. Every complete match receives ON MATCH; when none exists, it creates every
unbound node and relationship and runs ON CREATE once. An existing partial path does not supply
unbound parts. Bind node variables with an earlier MATCH to reuse existing identities. A repeated
or already-bound node must be a bare variable without labels or properties (CG03006, including
EXPLAIN). Repeated unbound node variables create one node and may form a self-loop. Relationship
variables must be newly declared by MERGE (CG03007 for an incoming declaration, including EXPLAIN);
a relationship variable cannot occur twice within the same MERGE path (CG05001).

Each clause takes one path; use successive MERGE clauses for separate decisions. Either branch
order is accepted, with repeated branches; each kind's SET items append in source order and
rendering preserves that order within each kind. Multiple paths are CG00002.
Property maps evaluate once per input row against the incoming scope. Equalities must be finite,
non-null storage scalars. The parser first reads each complete property expression: direct
list/map literals, comprehensions and unindexed slices retain CK00001; indexed scalar results
are accepted. Other proven or evaluated invalid equalities use CG03004; supplied parameters
retain their ordinary binding validation. Row-dependent equalities seek an available property
index with each row's evaluated value, ahead of label or relationship-type scans even when
their published count is zero; a dropped index falls back to a scan. A runtime NULL bound
node or absent bound node uses CG03005. MERGE does not
modify a bound entity to make the pattern fit. Nodes require creation-compatible label conjunctions;
relationships need exactly one type. Fixed either-direction relationships match either
stored orientation; creation uses the source's left-to-right order. Incoming arrows reverse that order.

Earlier MERGE creations and SET changes are visible to later input rows and stages through writer
overlays. Both branches use ordinary SET's item ordering, schema validation, NULL removal, no-op
and affected-count rules. ON CREATE may supply Required properties: existence validation runs
after that branch, and an entity still missing a Required property refuses with CG03003 and
rolls back the statement. Created entities count once; changed pre-existing entities count once
per statement. An empty input produces no decision or creation. RETURN/WITH/NEXT compose normally;
EXPLAIN shows Merge, OnCreate and OnMatch without executing the probes or mutations. ExecutePaths
refuses MERGE before mutation. Variable-length and quantified update patterns remain refused.

Every decision uses the database writer lock followed by a logical pattern lock. Snapshot checks
the complete pattern against the latest committed view and reports retryable CG04024 if a decided
match changes/disappears or a decided creation gains a committed match. ReadCommitted refreshes
and re-matches after serialization. Pattern locks remain transaction-owned until commit/rollback;
any failed statement aborts its explicit transaction. Session or statement end while the database
is live reports CK04002, including writer, parent and pattern lock waits and late grants.
Database disposal takes precedence and reports CG09019, including engine shutdown during
UNWIND MERGE. No disk or wire version changes.

## SET and REMOVE

SET and REMOVE are source-ordered stages after an incoming clause. Leading SET/REMOVE is
CG00002. `SET n.p = expression` writes a scalar; NULL removes the key, while INSERT retains
explicit NULL properties. `SET n = {map}` replaces all properties, leaving labels unchanged;
Cypher `SET n += {map}` merges. NULL map values remove their keys. Items evaluate left to right,
and each row observes earlier rows' writes: k occurrences of one node with `SET n.x=n.x+1`
increment it k times. The final working copy is published once per updated entity per statement.
Type-and-value-identical assignments, adding an existing label and removing an absent key/label
are no-ops. Integer 1 and floating 1.0 are different stored values.

`SET n IS Admin`, `SET n:Admin` and D3 `SET n:A:B` add node labels; REMOVE accepts the same
label spellings and `REMOVE n.p`. Relationships allow property changes and retain their one
immutable type; setting or removing relationship labels is CG03003. Path, group and scalar
targets are CG03003. OPTIONAL NULL targets do nothing and count zero. SET/REMOVE refresh
all carried occurrences, including entities inside lists, maps and paths. New labels and keys
use INSERT's catalog discovery and schema validation; later MATCH stages see them.

Only literal whole maps are supported: `$p` and `properties(other)` as whole-map operands
are CK00001. Literal composite properties, including parenthesized literals, are CK00001; computed composite property values
are CG03003. MERGE uses the same SET items in its two branches. `+=` must touch; GQL combines it into one operator token without changing the
shared lexer. SHOW remains read-only (CG00007).

Affected counts include created entities plus distinct changed pre-existing entities. An entity
created then updated counts once. Mutating RETURN statements report this count too. An entity
still counts and publishes a replacement if a later item restores its original value, preserving
Snapshot write conflicts. Only assignments that were all no-ops skip storage. INSERT followed
by SET stores the final working copy once, with the same identity throughout the statement. ReadCommitted
updates refresh their statement snapshot after acquiring the writer lock; Snapshot updates use
first-updater-wins. ExecutePaths refuses either mutation stage with CG05001.

## RETURN

RETURN accepts optional DISTINCT/ALL and either `*` or comma-separated expressions with optional
AS aliases. ALL is the default. Standalone `RETURN 1 + 1 AS two` returns one row containing 2.
RETURN uses WHERE's value expressions, including named parameters, arithmetic, concatenation,
IS null/truth tests and labeled predicates. An unaliased column uses normalized source text:
comments removed and token spacing normalized, preserving spelling, quoted text and grouping.
This naming policy is the owner's default; the available ISO 14.11 preview does not establish
implicit computed names (see [the standards check](DESIGN.md#return-expressions-and-duplicate-elimination-1141)).

RETURN * lists named bindings in first-declaration order, omitting anonymous and repeated
elements; `(a)-[r]->(b)` yields a, r, b. Quantified variables are included as lists. With no named binding, it is CG00002. DISTINCT removes
duplicate projected tuples, treating NULLs as equal, numbers by exact value across runtime types,
strings ordinally, entities by ID and paths by ordered entity identities. The retained row keeps
its values' runtime types. Comparisons and IN use the same exact numeric values: 0.1m = 0.1d
is FALSE, 1 = 1.0 is TRUE, and mixed integer/Double comparisons above 2^53 retain every
integer bit. Signed zeros compare equal; NULL comparisons remain UNKNOWN while DISTINCT
groups NULLs. Overflowing numeric text such as `1e999` is a parse error, CG00004.
NaN and infinities supplied as AST literals or parameters fail planning with CG03003.
Arithmetic retains its promotion rules.
Bare binding references also permit entity equality and IS NULL tests in value expressions;
entity/path equality compares identity across independent materializations.

The wire Execute gate uses static planned projection kinds before data access or mutation.
A column that is itself a node, relationship or path is CG05001 with a message that names
ExecutePaths. `MATCH (a) RETURN *`, `INSERT ... RETURN a` and `INSERT ... RETURN *` fail this way,
before writing. A list or map can contain nodes, relationships and paths: `RETURN collect(a)`,
`RETURN [a, r]`, `RETURN {person: a}` and a group variable cross Execute, also after a write, with
the values of an in-process result. An entity counts as one of the 65,536 values, and its labels and
properties count toward the 16 MiB of a row (CG02013).
Computed scalar columns such as `a.age + 1` pass; EXPLAIN returns scalar descriptions even for
entity projections. ExecutePaths accepts one bound variable, DISTINCT included, or star over one
named binding. Computed/multiple columns or star over several bindings are CG05001. The
GraphPathResult and completion diagnostics keep their existing wire shape.

Final column names, both implicit and explicit, must be unique ordinally and case-sensitively.
Duplicates raise planning diagnostic CG01015 before reads or mutations, even under EXPLAIN
or on empty matches. Path-request shape errors retain precedence. Thus `RETURN 1 AS x, 2 AS x`
fails, while `RETURN 1 AS x, 2 AS X` succeeds.
Unbound projection variables/parameters are CG05001; `p.name` on a path is CG03003.
`RETURN a {.name}` is CK00001 naming MAP PROJECTION. Immediate return-after-delete remains CK00001. NEXT and WITH, including WITH DISTINCT, execute as described below. CASE and composite values are described below.

## LET, FILTER, FOR/UNWIND, NEXT and WITH

A statement is an ordered binding-table pipeline. LET binds one or more new variables (`LET x = 1, y = x + 1`); FILTER and FILTER WHERE keep TRUE only. FOR x IN list and Cypher UNWIND list AS x expand lists and preserve NULL elements. A NULL list produces zero rows. Non-lists, including strings and byte[], give CG02013. This deliberately differs from Neo4j's scalar UNWIND, which produces one row. FOR WITH ORDINALITY/OFFSET is outside T1 (CK00001).

RETURN ... NEXT and Cypher WITH project a new scope using the same expressions, aliases, star and DISTINCT/ALL as final RETURN. Only aliases and bare variables are referenceable afterward; unaliased computed columns are allowed but unreferenceable, an explicit superset divergence from Cypher. WITH DISTINCT compares tuples with RETURN's exact numeric comparer. RETURN * includes LET/FOR variables and expands carried columns in projection order. NEXT and FOR are also accepted as variable names and AS aliases.

WITH supports GROUP BY, ORDER BY, OFFSET/SKIP, LIMIT and WHERE. Without DISTINCT/grouping, ORDER BY and WHERE can read incoming variables as well as aliases; aliases shadow the incoming scope. With DISTINCT/grouping they read only projected/grouped values. WHERE filters after ordering and paging. Int64 COUNT metadata, entity kinds, optionality and possible composite values survive projection boundaries.

NEXT requires RETURN on a read segment, and cannot trail a statement. A modifying segment without RETURN passes one empty binding and no variables to NEXT. INSERT and DELETE run in source order; deleted variables leave scope (a later reference is CG03003). Statements see their own writes, so INSERT (:T {k:1}) MATCH (t:T) RETURN t.k works even for a new label. INSERT maps evaluate scalar expressions against each row, enabling FOR name IN $names INSERT (:Person {name:name}); composite properties remain unsupported.

LET/FOR cannot rebind a name in scope (CG03003). Dropped or unaliased variables are unbound (CG05001). Standalone ordering/page stages remain CK00001, including after the new clauses. Within CALL, DELETE may precede a RETURN of surviving values. At statement level, immediate RETURN after DELETE remains CK00001. FOREACH, named CALL and NEXT YIELD remain excluded; returning and unit CALL execute as described above; UNION combines complete read-only operands. Read stages stream owned slot bindings; mutation target tables materialize within the shared memory budget. The final projection alone drives scalar/composite wire admission; read-only composed entity/path results use ExecutePaths, while any write stage rejects a path request.

## Aggregates and GROUP BY

RETURN accepts COUNT(*), COUNT(expr), SUM, AVG, MIN, MAX and COLLECT_LIST, with optional
DISTINCT or ALL inside the parentheses. Cypher collect is an exact alias of COLLECT_LIST.
COUNT(DISTINCT *) and COUNT(ALL *) are CG00002. Every non-aggregated RETURN item is an implicit grouping key;
ISO `GROUP BY` must list exactly those items' names, in any order; equivalent input expressions
are also accepted. Plain variables resolve to RETURN names first; aggregate aliases are CG05001.
`GROUP BY ()` denotes no keys and raises the usual mismatch error if non-aggregate items exist. Duplicate RETURN keys
count once. Mixed aggregate expressions may compose grouping keys or read grouped entities' properties,
as described in [DESIGN.md](DESIGN.md#aggregates-and-grouping-1147). GROUP BY without an
aggregate eliminates duplicate keys. RETURN aliases bind plain grouping names and the later
ORDER BY stage, where they shadow input variables; RETURN expressions retain input scope.

NULLs are skipped. COUNT(*) counts rows and COUNT(expr) counts non-null values. Count is
always Int64, including zero and wire column metadata. SUM returns Int64 for integral
inputs, Double when any retained input is floating, and Decimal when any is Decimal or
UInt64 (Decimal takes precedence). A floating input of a Decimal sum or average counts by the
digits it prints: `0.1` adds `0.1`. Exact Decimal sums retain the largest input scale, with
integral inputs at scale zero. Mixed integer/floating sums promote the exact integer total once.
AVG returns Double for integers/floats and Decimal when
any retained input is Decimal. Numeric errors use CG02013. MIN/MAX preserve the chosen
input's type and use ORDER BY's exact numeric and composite ordering. DISTINCT inside an
aggregate and grouping use RETURN's exact equality, including NULLs inside lists/maps.
COLLECT_LIST returns a list of non-null inputs, preserving duplicates and input order unless
DISTINCT is specified. Wire lists use GraphValueCodec.

Empty/all-NULL input yields count 0, sum 0, avg/min/max NULL and collect an empty list.
An aggregate without grouping keys always returns one row; an empty keyed match returns
none. Grouping precedes projection, RETURN DISTINCT, ORDER BY, OFFSET/SKIP and LIMIT,
so ordering by an aggregate alias sees the computed group value. Neither paging nor grouping
reduces the input match bound. Nested aggregates, aggregates in WHERE/GROUP BY, unequal
GROUP BY keys and ungrouped ORDER BY references fail at planning with CG05001.
ExecutePaths retains its existing CG05001 projection message. HAVING, STDDEV_SAMP,
STDDEV_POP, PERCENTILE_CONT and PERCENTILE_DISC are CK00001; WITH uses the same aggregation stage.

## ORDER BY, OFFSET, SKIP and LIMIT

Queries without ORDER BY have no guaranteed row order. A later-position anchor can change their
result row order while preserving the order of elements within each matched path.

After RETURN or WITH, `ORDER BY expression [ASC|ASCENDING|DESC|DESCENDING] [NULLS FIRST|LAST]` accepts multiple keys,
RETURN aliases and projected expressions. ASC is the default. NULL sorts last in ASC and
first in DESC (Cypher); explicit placement overrides it. This differs from Cohesion SQL's
NULL-first ASC. NULLS, FIRST and LAST are contextual words and remain available as names.
Strings sort ordinally and numbers compare exactly. The ascending family order is map,
node, relationship, list, path, vector, point, timestamp, date, string, Boolean, number, NULL. Lists are lexicographic;
maps compare count, sorted ordinal keys, then corresponding values. Nested NULL sorts last.
Equal keys retain input order. CASE, COALESCE and composite values can supply keys.

Without DISTINCT, keys may use unprojected bindings; with DISTINCT they must reference
projected values (CG05001 otherwise). DISTINCT precedes sorting. OFFSET (Cypher SKIP)
then drops rows and LIMIT truncates them. OFFSET/SKIP must precede LIMIT; LIMIT followed by OFFSET/SKIP, duplicate
OFFSET/SKIP/LIMIT and ordering after paging are CG00002. Counts are unsigned Int64 literals
or `$name`/`@name` parameters. Invalid literal forms are CG00002 and overflow is CG00004.
Parameters must hold non-negative integral values in the signed 64-bit range; invalid
graph values, including NULL and floating types, fail CG02013 before reads or writes. Non-finite and unsupported CLR values fail CG03003 during binding.

Paging after a write never reduces what the write changes. LIMIT without ORDER BY can stop
upstream work, also ahead of a write in the same statement:
`MATCH (n:Person) WITH n LIMIT 10 SET n.seen = TRUE` reads ten nodes, and an error that only a
later node would raise is not raised. Ordered finite pages retain a top set bounded by
OFFSET + LIMIT. Grouping consumes its
input incrementally. Final rows and paths remain materialized within the statement memory budget;
the default 256 MiB grant preserves the former 100,000-row envelope for one-property SET,
FOR/INSERT, entity RETURN and QueryPaths, except for text-index posting maintenance described below. Capacity depends on row width and retained intermediate
state: larger workloads can still fail with CG05020. Raise GraphDatabaseEngineOptions.QueryMemoryBudget
(and QueryWorkBudget when needed) on the server to increase capacity; in-process GraphQueryLimits
can only lower those ceilings. TraverseAsync also uses these grants and now has a default
1,000,000-unit physical-work ceiling (CG05004), where it previously had no cap. Row and path
requests share this stage (#1533, D4).
Standalone ORDER BY/page statements before RETURN remain CK00001. WITH and aggregate ordering execute through the same per-stage pipeline. See [ordering design](DESIGN.md#ordering-and-paging-1142).

## Point and vector values

Both constructors take one argument and propagate NULL. The profile adds `point`
and `vector` as functions. The same contextual names serve as property types
in closed graph types and type constraints. No reserved words are needed.

```gql
INSERT (:Place {position:point({longitude:12,latitude:51,height:6}), v:vector([2,3.5])})
MATCH (n:Place) RETURN n.position.latitude, n.position.crs, n.v
LET p=point({x:1,y:2,z:3}) RETURN p.x,p.y,p.z,p.srid
```

**Points**

`point({x, y [, z] [, crs]})` takes a map with numeric coordinates. The default
is Cartesian. `point({longitude, latitude [, height]})` defaults to WGS-84.
The geographic form also accepts z for height. Use a case-insensitive CRS name
or an integral `srid` to select a reference. An unknown field fails with CG02013 even when its value is NULL.
If all field names are recognized, a NULL field returns NULL.

| CRS name returned by p.crs | p.srid | Coordinates |
| --- | --- | --- |
| unspecified | 0 | x, y and optional z |
| wgs-84 | 4326 | longitude and latitude, or x and y |
| wgs-84-3d | 4979 | longitude, latitude and height, or x, y and z |
| cartesian | 7203 | x and y |
| cartesian-3d | 9157 | x, y and z |

`wgs-84-2d` also selects 4326. WGS-84 longitude wraps to [−180, 180].
Latitude must lie in [−90, 90]. The unspecified reference is an extension to
[Neo4j point values](https://neo4j.com/docs/cypher-manual/current/values-and-types/spatial/).
The functions here accept maps. General geometry and geography values cannot be
used as points. Distance and box calls accept point values directly.

`p.x`, `p.y`, `p.z`, `p.crs` and `p.srid` work for all references.
`p.longitude`, `p.latitude` and `p.height` work for WGS-84. A missing third
coordinate returns NULL. These eight names can follow a stored property.
Equality checks SRID and every coordinate including the presence of Z.
Point inequalities return NULL, even for identical points. ORDER BY compares
the numeric SRID and then X, Y and Z, with absent Z first for SRID 0.

**Spatial functions**

`point.distance(a,b)` returns Float64. In Graph, if either argument evaluates
to a non-point at run time, the result is NULL. For SRIDs 0 and 7203 use Euclidean
distance in X and Y. For 9157 include Z. Distances use the input units.
For 4326 use great-circle metres on a sphere of radius 6,378,140 m.
For 4979 the [Neo4j spatial functions manual](https://neo4j.com/docs/cypher-manual/current/functions/spatial/)
specifies “First, a haversine formula over a spherical Earth is used, at the average height of the two points.”
Graph computes the same central angle θ by atan2 of the cross product magnitude
and dot product. The result in metres is
`hypot(θ × (6378140 + (heightA + heightB)/2), heightA − heightB)`.
The approximation is intended for points near the surface.

`point.withinBBox(p, lowerLeft, upperRight)` returns Boolean. In Graph, if the
tested value or either corner evaluates to a non-point at run time, the
result is NULL. Every face, edge and corner is inclusive. A Cartesian box is
empty if a lower ordinate exceeds the corresponding upper ordinate. In geographic coordinates longitude
runs east from the first corner to the second. A greater first longitude
crosses the 180th meridian, including both −180 and +180. Reversed latitude
gives an empty box. For 4979 and 9157 the third coordinate must also lie in
the closed interval and a reversed interval is empty. These choices follow
the manual's longitude and latitude rules. Its example includes a boundary.
It does not explicitly specify every Cartesian reversal or the third-axis test.

Both functions return NULL for any NULL argument or unequal SRIDs, including
2D versus 3D in the same family. Graph treats non-point values from properties,
variables and expressions as NULL so that a scan and a point index seek agree
on mixed properties. A wrong-kind literal or direct parameter gives CG03003
during planning. The existing NULL-first rule applies to known NULLs.
Invalid arity gives CG00002. The radius in a distance comparison is a separate
operand and follows the ordinary comparison rules.

Graph additionally accepts SRID 0 and treats it as planar XY for these two
functions even when it carries optional Z. Point equality still compares Z. The names are case-insensitive
and recognized only as complete calls. `point.distance` without parentheses
can name a property. No identifier becomes reserved.

**Vectors**

`vector([1, -2.5, 3])` creates a dense vector. A `DatabaseVector` parameter
already has this type. A numeric list or CLR float array remains a list until
converted. The constructor infers the dimension from its single list and
converts each number to finite Float32. The dimension is fixed per value,
from 1 through 16,000. [Neo4j's vector constructor](https://neo4j.com/docs/cypher-manual/current/values-and-types/vector/)
also takes a dimension and coordinate type, offers integer and floating types
and limits vectors to 4,096 dimensions. This dialect has no type or dimension
arguments or vector arithmetic. [Vector indexes and SEARCH](#vector-indexes-and-search)
support cosine and Euclidean ranking, with exact scalar functions for both.

Equality requires identical dimensions and component values. Signed zero
compares equal. Following [Neo4j ordering](https://neo4j.com/docs/cypher-manual/current/values-and-types/ordering-equality-comparison/),
ORDER BY compares dimensions first, then coordinates lexicographically.
The relational operators `<`, `<=`, `>` and `>=` refuse vectors with CG02013.

**Refusals and storage**

* Invalid call arity in GQL is CG00002. For the point and vector constructors,
  a statically incompatible argument is CG03003. A runtime kind or conversion
  error is CG02013.
* CG02013 covers missing, mixed, unknown or nonnumeric coordinate fields, two
  vertical coordinates, nonfinite numbers, invalid latitude, unknown CRS or SRID,
  both reference selectors, mismatched dimension or reference, unknown point
  members and geographic member access on a nongeographic point.
* CG02013 also covers empty or oversized vectors, NULL or nonnumeric components,
  overflow to infinity and underflow of a nonzero component to zero.
* Exact property indexes refuse point or vector keys with CG03003 at creation
  or write. Text indexes skip them. A declared property type mismatch is CG03003.
* A node or an edge with its names and all of its values fits 16 MiB. Larger
  elements fail with CG02009. Retained statement memory exhaustion raises CG05020.

## Core functions and CAST

The [complete function table](DESIGN.md#core-scalar-functions-and-cast-1148) records ISO forms,
Cypher aliases and Cohesion extensions, signatures, result types and strict NULL behavior.
Element/path functions include element_id (elementId), labels, type, properties, keys,
startNode/endNode, path_length (length), nodes and relationships (edges). IDs are stable
strings; id() is rejected with guidance to element_id. Labels and keys are ordinal-sorted;
path lists retain traversal order and non-null element proofs through aliases. Entity-valued results fail the static wire Execute gate
before writes; scalar property access through them is legal. labels/keys/properties lists/maps
use GraphValueCodec.

Strings support lower/upper (toLower/toUpper), trim, substring, replace, char_length/
character_length and size over strings or lists. Character counts and substring indexes count
Unicode code points. Cypher substring is **0-based**, with an optional length. Floating coordinates truncate toward zero before validating
the resulting nonnegative Int32 range; invalid ranges use CG02013, past-end gives empty string. SQL's
1-based SUBSTRING FROM/FOR spelling is not part of this GQL subset. Casing is invariant;
TRIM removes U+0020 spaces, REPLACE is ordinal and bounds expansion before allocation, including
empty-search insertion: replace('abc','','X') yields 'XaXbXcX'.

Math supports abs, ceil/ceiling, floor, round, sqrt, mod, ln and log. abs/ceil/floor/round
preserve the input numeric type; unsigned inputs become Decimal. Neo4j returns Float for
ceil/floor/round, so this differs while preserving exact integer equality above 2^53.
Round ties go **away from zero**; optional precision is nonnegative. sqrt and logarithm
invalid domains fail with CG02013, never NaN. ISO ln(x) and log(base,x) are supported;
Cypher log(x) is an extension returning the natural logarithm. MOD shares % promotion and
zero-divisor behavior. NULL input returns NULL before signature kind/domain checks.

CAST supports INT/INTEGER, INT64/BIGINT, REAL, FLOAT/FLOAT64/DOUBLE [PRECISION], DECIMAL/NUMERIC,
STRING/CHAR/VARCHAR, BOOL/BOOLEAN, DATE, ZONED DATETIME and TIMESTAMP WITH TIME ZONE.
It follows Cohesion SQL's shared conversions: a fractional-to-integer or invalid-value cast
raises CG02013. Nonzero DOUBLE/REAL underflow to zero also raises CG02013; DECIMAL
converts directly through invariant text to REAL, avoiding double rounding. Timestamp-to-string
uses optional fractional digits (SQL FFFFFFF), omitting whole-second fractions. INT32, SMALLINT,
FLOAT32, TIMESTAMP WITHOUT TIME ZONE and LOCAL DATETIME are recognized unsupported CAST
targets (one CK00001 naming the complete type). Cypher toString/toInteger/toFloat/toBoolean are extensions: toInteger truncates
fractions, Boolean converts to 1/0, and unparsable conversion strings give NULL. Numeric
string/Decimal overflow still fails; toInteger saturates finite floating overflow as Neo4j does. CAST renders Boolean strings uppercase; toString renders them lowercase.

CURRENT_DATE and CURRENT_TIMESTAMP are niladic without parentheses, returning UTC DateOnly
and DateTimeOffset. One instant is captured before beginning the transaction: all rows and
stages, and all statements in an explicit API transaction (also ReadCommitted), reuse it.
Every autocommit statement captures its own; START TRANSACTION / COMMIT / ROLLBACK on one
wire connection share the explicit transaction instant.
The clock seam remains internal. Dates and timestamps compare/sort by date or UTC instant;
total ordering places zoned timestamps then dates between paths and strings. Temporal values
cannot become stored graph properties: proven kinds fail planning with CG03003 for MATCH
and INSERT maps; dynamic values fail with CG02013 and the statement rolls back.

Unknown calls use CG00010 naming the function. Scalar/aggregate parsed arity uses CG00002;
hand-built invalid arity and unbound arguments use plan-time CG05001. Provable wrong kinds
generally use plan-time CG03003. Dynamic wrong kinds and value failures use CG02013.
The [spatial functions](#point-and-vector-values) return NULL for non-points at run time. EXPLAIN checks
signatures without evaluating calls. toBoolean requires integral numeric kinds; Boolean
numeric CAST is CG03003. Ordinary function names remain valid variables and keys.
CURRENT_DATE, CURRENT_TIMESTAMP, CURRENT_TIME, LOCAL_TIME and LOCAL_TIMESTAMP are ISO reserved
words: every unquoted binding site is CG00002; quoted names bind and are referenced quoted.
CAST is contextual: followed by `(` it starts CAST; elsewhere it is an identifier, as in
`MATCH (cast:Movie) RETURN cast.title`.
Recognized unsupported calls (temporal constructors, head/last/tail/reverse/range,
ELEMENTS, CARDINALITY, LTRIM/RTRIM/BTRIM, LEFT/RIGHT, LOG10 and Cypher
toStringList/toIntegerList/toFloatList/toBooleanList) keep CK00001 in call position, preserving variables such as date.
CURRENT_TIME/LOCAL_TIME/LOCAL_TIMESTAMP and named procedure calls also remain CK00001.
Runtime errors precede ResultHeader and retain the pooled session. Every declared function
and alias has live evidence in the profile coverage guard.

## CASE and composite values

Simple and searched CASE select the first TRUE comparison/predicate; WHEN NULL never
matches. No match without ELSE yields NULL. Selected branches evaluate lazily, preserving
their runtime type. COALESCE returns the first non-NULL argument; NULLIF returns NULL for
TRUE equality, otherwise its first argument. These are ISO case abbreviations, not functions.

Lists [1, a.name, [2]] and maps {name:a.name, n:1} work in WHERE, IN and RETURN.
Parameters accept IList (object arrays and List<long>, excluding binary byte[]) or
IReadOnlyDictionary<string, object?> maps, and preserve scalar element types. Results use
object arrays and read-only ordinal maps. Negative indexes count from the end; out-of-range
indexes and missing fields yield NULL. {k:{j:1}}.k.j and $m.k access fields; $l[0] indexes
a list. Invalid index/key/container types use CG02013. Stored a.b.c remains CK00001 except for the eight point members. INSERT composite properties stay unsupported: syntax is
CK00001 naming graph storage, parameters are CG03003. (n $props) remains CK00001.

Equality is structural and three-valued: differing lengths/key sets or a FALSE field yields
FALSE; otherwise a NULL field comparison yields UNKNOWN. IN, simple CASE and NULLIF
reuse this rule and exact numbers (0.1m differs from 0.1d, 1 equals 1.0). DISTINCT groups
corresponding NULLs structurally. Lists order lexicographically; maps compare count, sorted
ordinal keys, then values. Encountered NULL/incomparable values yield UNKNOWN in predicates.
ORDER BY uses the total order above. CASE/composite values containing possible
entities fail the static wire Execute gate before mutations, including on empty matches.

Simple CASE accepts comma-separated WHEN operands, comparison parts (=, <>, !=, <, <=, >, >=),
and IS NULL / IS NOT NULL. Its operand evaluates once; comparisons use the same exact rule as WHERE.
Entity expressions support scalar property reads through (a).name, COALESCE(b,a).name and a['name'].
Constructed values exceeding depth 64, 65,536 values or 16 MiB fail with CG02013 inside the
statement transaction, including in process; the statement's writes roll back.

GraphValueCodec encodes parameters and composite result values. The codec bounds are depth 64, 65536 total values and 16777216 bytes.
Malformed components are ProtocolViolation. Path properties use dedicated tags for vectors and points.

## Pattern comprehensions

`[ [p =] (a)-[r:T]->(b) [WHERE predicate] | projection ]` returns one ordered list per
outer row, retaining duplicate matches and NULL projections. It accepts nonempty relationship
chains and the existing ISO/Cypher relationship quantifiers. All MATCH directions accept
ISO postfix quantifiers on both bracketed and abbreviated connectors (`->`, `<-`, `-`, `<->`),
including `->{1,2}`, `->+` and `->*`. The optional path name binds the
whole matched path locally and can shadow an outer name. Other existing pattern names
correlate; new names stay local. NULL correlated entities and zero matches return `[]`.
WHERE keeps TRUE only. Projection is required and cannot aggregate over the inner matches.
Pattern collections can nest and appear in RETURN, WHERE, scalar SET values, aggregate operands,
list comprehensions, list predicates and reduce. Existing limits, cancellation and scalar-only
property storage apply. EXPLAIN shows CollectApply, its correlated names and inner projection.
Lists of scalars, nodes, relationships and paths use GraphValueCodec.
Path modes, selectors, parenthesized quantified groups, map comprehensions and allReduce are
outside this form. See [reference semantics](DESIGN.md#pattern-comprehensions-1736-gq-c3).

## List comprehensions and slices

`[x IN list [WHERE predicate] [| projection]]` preserves source order. The source evaluates
once in the outer scope; x shadows an outer name only in the filter/projection, including nested
comprehensions. Missing projection keeps each element. WHERE keeps only TRUE and skips projection
for FALSE/NULL. A NULL list returns NULL; an empty list returns []. Names and parameters still
validate before execution. Known non-Boolean filters fail planning with CG02013 even for
empty/NULL sources and under EXPLAIN; unknown filter types retain runtime validation.
Aggregates can supply the source; body aggregates fail CG05024.

Slices `list[from..to]`, `list[from..]` and `list[..to]` use inclusive start,
exclusive end and omitted zero/list-length defaults. Negative bounds count from the end; bounds
clamp, and reversed ranges give []. Explicit NULL bounds or NULL sources give NULL. Planning
rejects both omitted bounds (CG00012) and known non-integer bound types (CG02014), even under
EXPLAIN. Dynamic numeric bounds truncate toward zero then require Int32 range, matching Neo4j
runtime conversion. Invalid list sources or bounds
are CG02014; filters require Boolean/NULL (CG02013).

Projections over entity groups/path lists, such as `[r IN rs | r.w]` and `[r IN rs | r]`, cross
Execute with GraphValueCodec. Each visited element/copy consumes
statement work (CG05004); every materialized list and nested result shares the memory grant
(CG05020). Constructed-value bounds retain CG02013, and failure rolls back writes.

Pattern comprehensions collect correlated matches as described below; map comprehensions and
allReduce remain outside this plan. See [reference semantics and shape propagation](DESIGN.md#list-comprehensions-and-slices-1736-gq-c1).

## Reduce and list predicates

The Cypher binding forms `reduce(acc = init, x IN list | expression)` and
`all|any|none|single(x IN list WHERE predicate)` execute in any value position, including
WHERE, RETURN, aggregate operands, comprehensions, scalar property values and MERGE actions.
WHERE is required for each list predicate. ALL as a projection/aggregate set quantifier
remains separate from `all(...)`. At a set-quantifier position, a top-level WHERE identifies
the list predicate; `RETURN ALL (1+2)` and `count(ALL (x IN [1]))` keep their previous meaning.

The source evaluates once in the enclosing scope. Reduce evaluates its seed once after a
non-NULL source, then visits elements in order, assigning each body result to the accumulator.
A NULL source returns NULL without evaluating the seed or body. An empty list returns the
seed. The accumulator may change type, including to a list/map or NULL. The iterator and
accumulator shadow outer names only inside the body; they have distinct, case-sensitive names.
Nested binding forms restore the enclosing values. All names and parameters validate during
planning even when no body will execute. Aggregates may supply a source or seed; body aggregates
are CG05025. Missing/empty declarations or identical reduce names are CG01018.

| Predicate | Empty list | Decisive result | Otherwise |
| --- | --- | --- | --- |
| all | TRUE | First FALSE returns FALSE | NULL if any test is NULL, else TRUE |
| any | FALSE | First TRUE returns TRUE | NULL if any test is NULL, else FALSE |
| none | TRUE | First TRUE returns FALSE | NULL if any test is NULL, else TRUE |
| single | FALSE | Second TRUE returns FALSE, including after NULL | NULL if any test is NULL, else exactly one TRUE |

Every predicate returns NULL for a NULL list. A NULL element is passed to the predicate;
`x IS NULL` can therefore return TRUE. Tests must produce Boolean or NULL. Known non-Boolean
tests fail planning with CG02013, including empty/NULL inputs and EXPLAIN; unknown types are
checked only for visited elements. Non-list sources use CG02015, during planning when known
and otherwise at evaluation. Malformed binding bodies/quantifier ASTs use CG05025.

Each visited element consumes statement work (CG05004). Sources and the current accumulator
remain charged while nested expressions run; replacement releases the previous accumulator.
Nested expressions share the memory grant (CG05020), and failures release ownership and roll
back writes. EXPLAIN validates and describes the forms without invoking expressions.

Scalar reductions over entity groups, such as `reduce(s=0,r IN rs | s+r.w)`, cross Execute.
Shape analysis includes both the seed and possible repeated body results, so an empty source
cannot bypass the Execute gate for a result that is itself an entity. Lists and maps use
GraphValueCodec, also with entities. See [design and local reference
evidence](DESIGN.md#reduce-and-list-predicates-1736-gq-c2).

## Point indexes

```gql
CREATE POINT INDEX places IF NOT EXISTS FOR (n:Place) ON (n.position)
CREATE POINT INDEX stops FOR ()-[r:STOPS]-() ON r.location
  OPTIONS {cartesianMin: [0, 0], cartesianMax: [1, 1]}

MATCH (n:Place) WHERE point.distance(n.position,$center) <= $radius RETURN n
MATCH ()-[r:STOPS]->() WHERE point.withinBBox(r.location,$lo,$hi) RETURN r
MATCH (n:Place) WHERE n.position = $center RETURN n
```

The [Neo4j point index statement](https://neo4j.com/docs/cypher-manual/current/indexes/performance-indexes/create-indexes/)
and Graph both take one node label or relationship type and one property.
Graph accepts `ON n.p` and renders `ON (n.p)`. All four relationship directions
listed for vector indexes are accepted and render undirected. Composite targets
and multiple owners give CK00001. Missing owners, receivers or properties
give CG00002 and a different receiver gives CG01022.

The optional flat map accepts only `cartesianMin` and `cartesianMax`, together
or both omitted. Each is a pair of finite numeric literals. Defaults are
`[-1000000,-1000000]` and `[1000000,1000000]`. Each minimum must be strictly
smaller than its maximum. Missing partners, repeated keys, malformed pairs,
nonfinite bounds and invalid order give CG00002. Unsupported options give
CK00001, including a parameter map, `indexProvider`, Neo4j's nested `indexConfig`
and dotted or backtick-quoted keys. These two settings replace
`spatial.cartesian.min` and `spatial.cartesian.max`. Graph shares them across
0, 7203 and 9157. The separate `spatial.cartesian-3d`, `spatial.wgs-84` and
`spatial.wgs-84-3d` bounds are unsupported. [Neo4j's configuration guide](https://neo4j.com/docs/cypher-manual/current/indexes/performance-indexes/using-indexes/)
describes restricting the indexed area. Graph keeps every point outside the
extent in a boundary cell. It clamps
queries too, including wholly external regions. Only selectivity changes.

Any of the five SRIDs qualifies. Different SRIDs use separate ranges.
Missing, NULL and other values add no entry. Graph indexes only the horizontal
coordinates and checks all required axes against the stored value.
The generated `index_<sha256>` uses the schema length-prefix rule with fields
Point, node or relationship, owner, property and the four effective coordinates
in min X, min Y, max X, max Y order. Signed zeros normalize to zero. Several
indexes may cover the same target. Neo4j checks for an existing name or an
equivalent index on the same schema. Graph's IF NOT EXISTS checks the index
name only and returns zero affected rows on a match. Duplicate names
give CG03008 without that guard. Creation discovers schema tokens and requires autocommit (CG04025).
`DROP INDEX` and dropping an unused owner remove the index. An absent named
drop without IF EXISTS gives CG01021. SHOW INDEXES reports POINT with NULL
ANALYZER, DIMENSION and SIMILARITY and omits the extent.

With the owner specified in MATCH, a positive top-level WHERE conjunct can use
`PointIndexSeek` for equality, `point.withinBBox` with the property first, or
`point.distance` below a radius (`<` or `<=`). Either distance argument can be
the property and the comparison can be mirrored (`r > distance` or `r >= distance`).
Bounds may come from literals, parameters or earlier bindings. The whole WHERE
is rechecked. NULL bounds produce no candidates. Unknown SRID ranges can be
empty. Wide covers, including distances past a hemisphere, use a scan. OR,
NOT, lower bounds on distance and dependencies on the element cannot supply
a seek. `ORDER BY point.distance(...) LIMIT k` uses ordinary ordering with
no nearest-neighbour access path. Build and query grants apply (CG05004
and CG05020). No multi-property, multi-label or general geometry index is available.

## Vector indexes and SEARCH

```gql
CREATE VECTOR INDEX articles IF NOT EXISTS FOR (n:Article) ON (n.embedding)
  OPTIONS {dimension: 3}
CREATE VECTOR INDEX messages FOR ()-[r:SENT]-() ON (r.embedding)
  OPTIONS {dimension: 3, similarity: 'euclidean'}

MATCH (n:Article&Published)
SEARCH n IN (VECTOR INDEX articles FOR $q WHERE n.year >= $year LIMIT 10) SCORE AS s
WHERE s > 0.75
RETURN n.title, s

MATCH ()-[r]->()
SEARCH r IN (VECTOR INDEX messages FOR [0,1,0] LIMIT $k) SCORE AS s
RETURN r.subject, s
```

A vector index belongs to one label or one relationship type and one property.
The canonical form is `ON (n.v)`. The bare form `ON n.v` is also accepted for
both nodes and relationships. The relationship pattern can be `()-[r:R]-()`,
`()-[r:R]->()`, `()<-[r:R]-()` or `()<-[r:R]->()`. Direction has no effect on
index membership. Rendering always uses the undirected pattern. Neither direction
nor property parentheses affect the generated name. A composite property list
gives CK00001, a missing receiver CG00002 and a mismatched receiver CG01022.

The flat OPTIONS map requires one integer
`dimension` from 1 through 2,000. The optional `similarity` string is case-insensitive
and accepts `cosine` (default) or `euclidean`. Missing, repeated or invalid values
give CG00002. The names of these options and functions introduce no reserved words.

Omit the name for an `index_<sha256>` name derived from length-prefixed UTF-8 fields
Vector, node or relationship, owner, property, decimal dimension and effective
lowercase similarity. IF NOT EXISTS checks the name. A duplicate rule name gives
CG03008. Several named vector indexes can share a target, including one covered
by a full-text index. Use `DROP INDEX name [IF EXISTS]` (absent name CG01021).
Dropping an unused label or type drops its vector indexes too. As with full-text
DDL, creation discovers missing schema tokens and requires autocommit (CG04025).

Membership follows the [Neo4j vector index rule](https://neo4j.com/docs/cypher-manual/current/indexes/search-indexes/vector-indexes/)
for vector values. The element must have the label or type, and the property must
hold a vector of exactly the declared dimension. Cosine also requires a nonzero
norm. Missing, NULL, wrong-kind, wrong-size and unrankable values contribute nothing.
Graph stores no list properties. Assigning a list literal directly fails the
ordinary composite property check (CK00001). A list parameter assigned as a
property gives CG03003. Neither failure changes the stored element or index.
Use `vector(list)` to store a vector.

```gql
MATCH pattern
SEARCH variable IN (VECTOR INDEX name FOR expression [WHERE predicate] LIMIT k) [SCORE AS alias]
[WHERE predicate]
```

The same [MATCH restrictions](#full-text-indexes-and-search) apply to both families.
An index-name parameter, inner SKIP or OFFSET, multiple SEARCH clauses on one MATCH
or an unsupported pattern give CK00001. A missing index, a different index family,
a wrong element kind or a definition too new for this snapshot gives CG01026,
including under EXPLAIN. The FOR expression can
use literals, parameters and earlier bindings. It accepts an existing vector or a
numeric list converted as by `vector()`, including a float array parameter. NULL
yields no hits. Other kinds, invalid components, wrong dimensions and a zero cosine
query give CG02013. Literal errors are checked during planning. Supply an integer
literal or parameter for k from 0 through 4,096. Missing LIMIT, a negative literal
or non-integer syntax gives CG00002. Invalid bound values give CG02013. Zero yields
no hits. Full-text LIMIT remains optional.

The scan tests the element's pattern labels or type and the inner WHERE before
counting a hit. Only the search variable, literals and parameters are in scope.
An earlier binding or peer endpoint gives CG01016. The alias becomes available after
the search. Normal Boolean and NULL rules apply. A WHERE outside the parentheses
filters the resulting page and cannot refill it. If a relationship pattern includes
endpoint labels, at least one orientation must satisfy them during the scan.
Each selected relationship then binds in all matching orientations, so an
undirected hit can bind twice.

At most k elements are selected per input row in descending score, then ascending
element id. Neighbor selection is approximate. If the visit bound prevents filling
the page, Graph ranks qualifying elements exactly under the same snapshot. A short
scan can also trigger this completion because ordered scans omit late discoveries.
EXPLAIN reports VectorSearch, the index, similarity, k, score alias and scan filter.
It cannot predict an exact completion. Work and memory exhaustion fail the statement
with CG05004 and CG05020.

### Similarity scores

Both SCORE AS and the exact [vector functions](https://neo4j.com/docs/cypher-manual/current/functions/vector/)
use Float32 components widened to Float64 for distance calculations. Higher is better.
For cosine similarity `c = dot(a,b) / (norm(a) * norm(b))` clamped to [−1, 1],
`vector.similarity.cosine(a,b)` returns `(1 + c) / 2`. With Euclidean distance d,
`vector.similarity.euclidean(a,b)` returns `1 / (1 + d²)`. Each result is Float64.
Either NULL argument yields NULL. Convert lists explicitly. A statically known
non-vector gives CG03003, a runtime kind mismatch, unequal dimensions or undefined
cosine gives CG02013. The functions accept the full stored vector dimension range.

```gql
MATCH (n:Article)
RETURN n.title, vector.similarity.cosine(n.embedding, $vector) AS s
ORDER BY s DESC LIMIT 10
```

### Differences from Neo4j vector search

- Neo4j permits omitted dimensions, dimensions through 4,096, stored numeric lists
  and multiple labels or types. Graph fixes one dimension and one owner, requires a
  vector property and refuses multiple owners or properties (CK00001).
- Graph accepts literal flat options. A nested `indexConfig` map with dotted keys
  such as `vector.dimensions` and `vector.similarity_function` gives CK00001.
  Use `dimension` and `similarity` directly. Option values cannot be parameters.
- Quantization settings such as `vector.quantization.type` and
  `vector.quantization.enabled`, search expansion via
  `vector.default_search_expansion_factor`, HNSW tuning and other unknown settings
  give CK00001. Graph indexes the original Float32 components.
- A WITH list of additional filter properties gives CK00001. Filter directly on
  the element. The deprecated `db.index.vector.queryNodes` and
  `db.index.vector.queryRelationships` procedures also give CK00001.
- Neo4j accepts numeric lists as similarity function inputs. Graph's scalar
  functions require vectors. Only SEARCH performs the implicit list conversion.
- Graph generates deterministic names and allows multiple indexes on one schema.
  It completes creation synchronously and makes the transaction's own writes visible.
- [Cypher 25 SEARCH](https://neo4j.com/docs/cypher-manual/current/clauses/search/)
  allows OPTIONAL MATCH and k through 2,147,483,647. Graph requires a single required
  MATCH, a literal index identifier and the smaller page bound above. Graph tests
  extra pattern labels in the scan. Neo4j post-filters them and restricts the inner
  predicate to supported operations on declared filter properties. Graph reads the
  candidate version and accepts ordinary predicates on any of its properties.
  The outer WHERE follows SEARCH. Graph permits named or label-constrained
  relationship endpoints under the same rules as full-text search.
- Graph orders equal scores by element ID and completes a short bounded scan
  exactly within the remaining grant. An approximate Neo4j search can return
  fewer than k neighbors even when enough qualify.

### Measured recall at ten

GraphVectorRecallTests compares 32 held-out queries with a brute-force ranking
over 5,000 vectors of 64 Float32 components in eight clusters (seed 7843). After
the initial build, ten transactions each insert, replace and delete 20 elements.
Two transactions roll back. The test reopens the database before searching. For
each metric and selectivity the denominator is 320 exact neighbors.

| Fraction passing inner WHERE | Cosine recall@10 | Euclidean recall@10 |
| --- | ---: | ---: |
| Unfiltered | 1.000000 | 1.000000 |
| 50% | 1.000000 | 1.000000 |
| 10% | 1.000000 | 1.000000 |
| 1% | 0.975000 | 0.968750 |

The unfiltered threshold is 0.95. Filtered recall describes this data set.
Every page contained ten distinct visible, qualifying elements and each score
agreed with its scalar function within an absolute tolerance of 1e-14.

## Full-text indexes and SEARCH

```gql
CREATE FULLTEXT INDEX articles FOR (n:Article|Note) ON EACH [n.title,n.body]
CREATE FULLTEXT INDEX messages FOR ()-[r:SENT|REPLIED]-() ON EACH [r.subject,r.text]
  OPTIONS {analyzer:'english'}

MATCH (n:Article)
SEARCH n IN (FULLTEXT INDEX articles FOR $query LIMIT 20) SCORE AS relevance
WHERE relevance > 0
RETURN n.title, relevance ORDER BY relevance DESC LIMIT 5

LET phrase = '"fast train"'
MATCH ()-[r]->()
SEARCH r IN (FULLTEXT INDEX messages FOR phrase) SCORE AS s
RETURN r.subject, s
```

Each CREATE names one or more distinct labels or types separated by `|` and one or more
distinct properties of the pattern variable. Missing or repeated names are CG00002.
Mismatched property receivers are CG01022. As with exact indexes, an explicit schema
command discovers missing tokens even under a CLOSED graph type. This leaves the
closed data-write rules intact (CG03014).
`DROP INDEX name [IF EXISTS]` uses the common namespace. Multiple names may describe
the same full-text target, including a pair already covered by exact and trigram
indexes. IF NOT EXISTS tests the index name. A generated `index_<sha256>` hashes
the length-prefixed fields FullText, node or relationship, effective analyzer, decimal
owner count, owners in declaration order and then properties in declaration order.

The shared analyzers are `simple` (default) and `english`. Names are case-sensitive
(CG03015). A full-text index covers string properties. A property holding any other
value contributes nothing. Graph does not store list property values. An element
qualifies under any owner if at least one indexed property holds a string, including
an empty string. An element with no terms still has a length entry. Phrases stay
within one field. Boolean operands can match across fields.

A full-text definition allows at most 127 properties. A normalized
posting key, including its field byte when present, fits 1,024 UTF-8 bytes. Excessive
keys and oversized definitions use CG02009.

`SHOW INDEXES` returns DATABASE_NAME, LABEL_ID, LABEL_NAME, INDEX_NAME, PROPERTY_KEY,
IS_UNIQUE, INDEX_KIND, ELEMENT_KIND, ANALYZER, DIMENSION and SIMILARITY.
Each owner and property pair has one row. INDEX_KIND is EXACT, TEXT, FULLTEXT, VECTOR or POINT.
Only VECTOR has a non-NULL DIMENSION and SIMILARITY. ELEMENT_KIND is NODE or RELATIONSHIP. The label columns give the type
identity and name for relationships. Only full-text indexes have an analyzer.

```gql
MATCH pattern
SEARCH variable IN (FULLTEXT INDEX name FOR stringExpression [LIMIT k]) [SCORE AS alias]
[WHERE predicate]
```

SEARCH follows one required MATCH and precedes its filter. Use a fresh named node
in a single node pattern or the fresh relationship variable of one hop. Labels,
types, endpoint bindings and directions are supported. An undirected match can
return two orientations of a relationship, or one for a self-loop. The query can
use a literal, parameter or expression over earlier bindings. NULL produces no hits.
The index must be an identifier. Planning and EXPLAIN check the visible definition,
method and element kind (CG01026), including for transactions older than creation.
EXPLAIN shows FullTextSearch, index name, analyzer, inner limit and score binding.

For each input row the index orders hits by descending shared frequency/proximity
rank with default weights and no normalization, then ascending element ID. These
scores differ from Lucene's numbers. SCORE AS binds a Float64. The inner limit
selects elements before label, type, endpoint and WHERE filtering. Supply an integer
literal or parameter from zero through 2,147,483,647. Negative literal syntax is
CG00002. Invalid values and non-string queries use CG02013. Ordinary binding,
WHERE, further MATCH, projection, ORDER BY and outer LIMIT rules then apply.

Query strings use [the shared Lucene subset](../../Assimalign.Cohesion.Database.Types.Text/docs/DESIGN.md#lucene-query-string-subset).
Bare terms default to OR. Quoted phrases, trailing prefix stars, groups, required,
optional and prohibited clauses, Boolean spellings and escapes follow that parser.
Empty and all-prohibited queries return no rows. Malformed strings or unsupported
constructs, including field selectors, fuzzy terms, proximity, boosts, ranges,
comparisons, regular expressions and unsupported wildcards, report CG02018 with the
construct or syntax error and zero-based UTF-16 offset. Each prefix is limited to
128 terms and 1,024 dictionary visits (CG02019). Graph work and memory limits
apply even with a small inner LIMIT (CG05004 and CG05020).

With the default 1,000,000 work units and 256 MiB, the first refusals below use CG05004.
The single-property fixture pads each value and the query with trailing spaces to the
specified character count. Each test executes both adjacent sizes and checks rollback.

| Operation | Value length | Query length | Last success | First refusal |
| --- | ---: | ---: | ---: | ---: |
| CREATE FULLTEXT INDEX on N.p containing red | 3,996 | — | 249 | 250 |
| SET n.p from red to blue | 3,996 each | — | 125 | 126 |
| SEARCH red returning key and score | 3,996 | 999,750 | 125 | 126 |

### Differences from Neo4j

The current [full-text index manual](https://neo4j.com/docs/cypher-manual/current/indexes/semantic-indexes/full-text-indexes/)
allows omitted names and assigns a random name. Graph generates a deterministic
name. Its default analyzer is simple. Neo4j defaults to standard-no-stop-words.
Graph permits multiple named full-text indexes on the same schema. Neo4j checks
schema equivalence as well as names. Graph completes backfill before returning from
CREATE, advertises no POPULATING state and updates synchronously in the element transaction.
Graph accepts only the flat analyzer option. Nested indexConfig, eventual consistency
and other options use CK00001. Graph requires an identifier where Neo4j allows an
index-name parameter in CREATE and DROP. Graph schema DDL
is autocommit only (CG04025).

The [Cypher 25 SEARCH template](https://neo4j.com/docs/cypher-manual/current/clauses/search/)
shows a required limit and allows a parameter for the index name. Graph allows an unlimited
search and requires a literal identifier. Graph rejects OPTIONAL MATCH, explicit path
selectors including ALL, path variables, path modes, inline property maps or predicates,
multiple parts, multiple hops, quantified paths, an already-bound search variable,
an earlier write, multiple searches on one MATCH and a search on an endpoint of a hop
with CK00001. Graph permits named and label-constrained endpoints for relationship
searches where the Neo4j template limits other variables and predicates. Inner
SKIP/OFFSET, WITH ANALYZER, index-name parameters and the deprecated
`db.index.fulltext.*` procedures also use CK00001. SEARCH, SCORE, FULLTEXT, EACH,
OPTIONS and ANALYZER are contextual and introduce no reserved words.

## Text indexes (#1644)

CREATE TEXT INDEX builds a nonunique node-label/property index over Unicode code-point
trigrams, with no case folding or Unicode normalization. Exact and text indexes may coexist
on the same pair; each kind permits one physical index. IF NOT EXISTS suppresses an existing
index name; otherwise equivalence compares the kind as well as label/property. Names retain the shared
ordinal schema-rule namespace. Omitted names are deterministic and distinguish text indexes.
DROP INDEX drops a named index of any method. SHOW INDEXES identifies the method.

A direct n.property string equality, CONTAINS, ENDS WITH or STARTS WITH on a required label in a MATCH AND
chain can seek the text index; inline {p:'x'} equalities and MERGE use the same selection.
The engine reads the postings of one trigram of the pattern and always rechecks the stored
value using the ordinal, case-sensitive predicate. Every trigram of the pattern leads to every
match in the same node order, so the engine can go on with a rarer one while it reads. It
starts with the first. After 16 postings it counts what is left of up to 16 trigrams, spread
evenly over the pattern, and goes on with the one that has the fewest left. A count stops at
four times the postings read so far, and at 65,536. When every trigram has more left than
that, the engine goes on with the same one and counts again each time it has read four times
as many. A search that ends within 16 postings never counts, and neither does a pattern with
one distinct trigram. There is no posting intersection. Each posting read costs one work unit,
as a visible label posting does. Counting costs none, and a search never reads more postings
than the pattern's first trigram has. Choosing the trigram reserves no memory.

A supplementary pair counts as one code point; combining sequences remain separate code points.
A pattern shorter than three code points uses a plain label scan, including empty strings, with
no prefilter on stored or statement-overlay rows. Parameters retain strict Unicode validation during
planning (CG03003). An in-process lone-surrogate literal is validated when evaluated
(CG02013); an empty scan evaluates no literal. NULL and
non-string values retain their ordinary predicate semantics and cannot supply a text seek.

Parameters bind for each execution before anchor selection; execution checks the actual
pattern again when opening the cursor. EXPLAIN reports TextIndexSeek or LabelScan for that
binding. A seek reports the predicate, parameter flag and mandatory stored-value recheck. It
also reports the anchor rule (`anchor=rarest_trigram`) and the number of distinct trigrams the
engine may count (`counted_trigrams`), because the choice falls while the search reads.
Unseekable patterns retain the ordinary LabelScan candidate. FULLTEXT and VECTOR indexes
support SEARCH and scoring.

Stored values shorter than three code points contribute no tokens; longer values contribute at most
N-2 distinct postings. This saves one key, posting and undo entry per short node version without
changing any statement's rows. A build costs two work units per node, the label visit and the value,
and reserves the memory of its trigrams and their nodes as it reads. A write consumes work per code
point, and its postings reserve memory before retaining keys/undo state. For a present string with L
code points, a SET costs one label visit plus L_old+L_new for each maintained text index. An
unrelated SET n.seen=true pays the same extraction and token maintenance, because the indexed value
moves to a new stored version. Extraction for a write reserves 128 bytes plus 256 bytes per distinct
token; staged rows and keys add their own charges. The defaults remain 1,000,000 work units and 256
MiB. Exhaustion fails atomically with CG05004 or CG05020. A long string is indexed in full or its
statement is refused, never silently omitted from an otherwise indexed row. In particular a write of
more than 1,000,000 code points to an indexed property exceeds the default work grant. Old snapshots
keep removed tokens and dropped trees until their snapshot pins release. A Snapshot writer maintains
dropped exact trees too: it reads its own writes and still refuses a point or vector value with
CG03003. Maintenance then persists a retirement receipt and frees at most 64 owner pages per pass,
deleting the receipt after its final batch. Reopen resumes pending reclamation. With one initial p
property per node and the default grants, measured adjacent pass/refusal boundaries are:

| Statement and values | Text: first refused row count | Exact: first refused row count |
| --- | --- | --- |
| MATCH (n:N) SET n.p='abcde', from p='vwxyz' | 82,545 (CG05020) | 141,133 (CG05020) |
| MATCH (n:N) SET n.seen=true, 40 code points / 38 distinct trigrams | 12,346 (CG05004) | 130,817 (CG05020) |
| CREATE TEXT INDEX / CREATE INDEX, 20 code points / 18 distinct trigrams | 500,001 (CG05004) | 500,001 (CG05004) |

These posting costs are an exception to the general 100,000-row envelope; row width, repeated
trigrams and other retained state change the boundary. A build charges two units per node, whatever
the length of its value. A text build keeps its trigrams and their nodes in memory until it has read
every node, so long texts reach the memory grant first (CG05020): 200,000 English paragraphs of 408
characters on average take 255 of the default 256 MiB.
Both charges come before any index page allocation, so a refusal leaves no abandoned build pages.
Exact and text builds write their sorted entries in batches of eight pages while retaining
their logical writer reservation through final publication. Failed or cancelled
builds retire committed batches in the live process after their creator releases its pin.
Retirement yields to size/interval checkpoints and pending checkpoint requests. These GQL
build grants remain statement-owned; direct GraphStore callers retain caller-owned accounting.
Exact-key workspace is reserved only by builds, through their high-water mark. No text index
adds exact-key workspace charges to ordinary INSERT, SET or DELETE, including one on the same label and property.

A text seek gives the rows and the errors of the label scan. For example,
MATCH (n:N) WHERE n.p CONTAINS 'abc' AND n.q + 1 > 0 RETURN n.k raises CG02013 for a node with
p='xabcx' and q='x', and not for one with p=5 and q='x', whose first condition is not true
([errors in a WHERE](#where-expressions)).

## Named scalar parameters

Node/relationship property maps in MATCH and INSERT, WHERE operands and RETURN expressions accept
`$name` and `@name`. `$name` is the ISO/Cypher spelling; `@name` is a Cohesion extension.
Names bind by their exact, case-sensitive bare name; one leading sigil on a map key is ignored.
`$1` binds key `"1"`, never a positional slot. Supplied NULL is bound; unused values are ignored.
Normalized-key collisions fail with CG01014, missing bindings with CG05001, and unsupported
or non-finite values with CG03003, all while planning. EXPLAIN applies the same checks.
Parameters keep their runtime scalar types during evaluation. Property writes apply
[numeric store assignment](#numeric-store-assignment). Value expressions admit lists and maps. Pattern property
maps remain scalar-only. See
[DESIGN.md](DESIGN.md#named-scalar-parameters-1102-1138) for the complete contract and hand-offs.
`$$name` and `(n $props)` remain CK00001; bare sigils and parameters in
identifier/DELETE positions are CG00002. #1102's `?` and `:name` diagnostics are unchanged.

## WHERE expressions

WHERE accepts AND, OR, XOR, NOT, comparisons, bare Boolean properties, IS [NOT]
NULL/TRUE/FALSE/UNKNOWN, numeric + - * /, % (Cypher MOD spelling), `||`, string +,
labeled predicates and parentheses. IN [items], STARTS WITH, ENDS WITH and CONTAINS
are Cohesion extensions. String predicates are ordinal, case-sensitive and UNKNOWN unless
both operands are strings. IN accepts a list-valued expression, including parameters. LIKE, BETWEEN, =~,
parenthesized EXISTS, quantified predicates and nested property access outside the point members remain CK00001;
the [braced EXISTS and NOT EXISTS forms](#exists-and-not-exists) are supported. IN (1, 2)
is CG00002 naming a list value.

WHERE keeps TRUE only. Logical operators use three-valued logic. Incomparable non-null values
are unequal; UNKNOWN is a Boolean literal represented by NULL. Incomparable ordering is UNKNOWN.
IN evaluates every list item before testing membership; a later value error raises CG02013
even when an earlier item matches. IN over an empty list is FALSE even for NULL;
otherwise a match wins, then a NULL operand or item yields UNKNOWN, otherwise FALSE.
Thus `1 IN [1, NULL]` is TRUE and `1 IN [2, NULL]` is UNKNOWN.
IS truth tests accept Boolean/NULL and return Boolean. Evaluated non-Boolean logical values
raise CG02013.

The conditions that a top-level AND joins in the WHERE of a MATCH have no order. Each is tested as
soon as the search has bound the variables that it names, so `MATCH (a:A), (b:B) WHERE a.k = 1`
reads the nodes B once for each A with the key 1. A condition that fails, for example with a
division by zero, raises its error for a row that all other conditions accept. The other rows
are excluded without an error: `WHERE 6 / a.k > 2 AND a.k > 0` and `WHERE a.k > 0 AND 6 / a.k > 2`
both skip a node with the key 0. FILTER, a WHERE inside a pattern, the WHERE of a MATCH with a path
selector and the WHERE of a statement with a CALL that writes test their conditions from left to
right and stop at the first one that is FALSE. An UNKNOWN one does not stop them there, so a later
condition can still raise its error.

A non-negated labeled predicate in a MATCH clause's top-level AND chain supplies required node
labels when its label expression is a pure conjunction: `MATCH (n) WHERE n:Keep RETURN n` and
`MATCH (n) WHERE n IS LABELED Keep RETURN n` anchor like `(n:Keep)`. Required labels also enable
property index seeks with inline or conjunctive WHERE equalities. The value can be a constant, a
parameter or an expression over the variables of earlier clauses and earlier paths, such as
`UNWIND $edges AS e MATCH (a:N {k: e.from})`. Bound entities take precedence,
then the smallest candidate estimate across property seeks, required labels,
pure pattern unions and fixed relationship-type anchors chooses the access path. Ties prefer
an exact equality seek, then node candidates in source order, then relationship candidates
in source order. A text index never changes the anchor position: it only replaces the label
scan at the node and label selected without text indexes. It cannot take another node's tie.
Text estimates use label cardinality alone. Estimates include
uncommitted work and affect plan cost only.
Any node position can anchor, including `(a)->(b) WHERE b:Keep`; EXPLAIN shows the chosen label
and node ordinal. The complete predicate still filters candidates. MVCC label postings limit
decoding to matching visible nodes, including a statement's pending additions and replacements.
Conjunctions seek the cheapest required label and retain the complete residual.

OR, XOR, NOT, IS NOT LABELED, truth tests and label expressions using `|`, `!` or `%` supply no
required labels. Requirements remain local to their MATCH clause. Pure pattern unions such as
`(n:A|B {k:1})` merge label ranges, suppress duplicate identities and compete by their summed
estimate with other positions, including `m:C` in `(n:A|B)->(m:C)`. EXPLAIN describes a union as
LabelScan with entity `A|B` and detail `combine=union`. Negation, wildcard and mixed expressions
keep their existing safe scan behavior. No result ordering is guaranteed without ORDER BY.

Fixed outer relationship patterns such as `(a)-[r:T]->(b)` and `(a)-[r:T|U]-(b)` can start from
the persistent relationship-type postings (#1633). Only selected types are read; all endpoint,
binding, property and path-mode checks still apply. Undirected/left-or-right patterns return both
orientations, with one orientation for a self-loop. Quantified edges, wildcard/negated/mixed
type expressions and WHERE-only relationship type predicates retain their existing safe paths.
EXPLAIN reports RelationshipTypeScan with selected names, edge ordinal, direction and
postings=(type_id,relationship). Its posting edge has no Expand row. Available anchor estimates
populate estimated_rows; actual_rows stays NULL. Label and type estimates count the postings that
no writer has deleted, without reading them during planning. Type estimates double for
unconstrained direction; property seeks use a count bounded to 512 physical entries
and 32 page visits, falling back conservatively to the label population when incomplete.
One label or type posting consumes one physical work unit, including the first one of every label
or type of a union, and both undirected orientations share it. A work refusal occurs before
inspecting the refused posting; LIMIT does not read ahead to the following posting, and
cancellation stops at the current one.
Each accepted hop consumes one viable unit. Statement-local additions/replacements and MVCC
snapshots follow the same semantics as other access paths. The engine's GqlProfileExecutionTests
EXPLAIN corpus and GraphRelationshipTypeAnchorTests cover this behavior.

Precedence from weakest to strongest; binary runs associate left:

| Level | Operators |
| --- | --- |
| 1 | OR, XOR |
| 2 | AND |
| 3 | NOT |
| 4 | Comparisons, IN, string predicates, optional IS null/truth tests |
| 5 | `\|\|` |
| 6 | Binary +, - |
| 7 | *, /, % |
| 8 | Unary +, - |
| 9 | Primary expressions and parentheses |

`TRUE OR TRUE XOR TRUE` is FALSE; `TRUE XOR TRUE OR TRUE` is TRUE.
The [GQL grammar](https://github.com/opengql/grammar/blob/main/GQL.g4#L2062) defines the shared
OR/XOR level; [Neo4j's GE07 entry](https://neo4j.com/docs/cypher-manual/current/appendix/gql-conformance/supported-optional/)
documents Cypher's different precedence.

Arithmetic promotion selects Double for any floating operand, otherwise Decimal for decimal/ulong,
otherwise checked Int64. Integer division truncates toward zero. Integral remainder by -1
is 0, including Int64.MinValue; Int64.MinValue / -1 raises CG02013. Zero divisors, overflow,
non-finite results and invalid arithmetic types raise CG02013; concatenation requires two
strings. Structured engine diagnostics carry code-free messages; the server sends CG02013 in Diagnostics before Error.

Expressions have no count limit. Recursive depth follows the thread's stack: CG00009 during
parsing, CG05008 in the engine. See [DESIGN.md](DESIGN.md#scalar-where-expressions-1140)
for the grammar, precedence, promotion decisions, comments and reference evidence.

## Wire diagnostics (#1105)

On the wire, Warning and Error diagnostics retain their complete code, severity, message and source span over the model wire. Information diagnostics are omitted.

## Structured failure tracing (#1350)

Thrown statement failures report their structured diagnostic code without exposing statement
text in tracing. Offline and unconfirmed-commit exception detail is unprefixed; Diagnostics
carries the existing model code. This adds no language syntax or diagnostic number.

## Safe index-history reclamation (#1195)

Background and unique-insert B-tree pruning preserve the statement's snapshot and all existing
language results. The shared coordinator supplies the safe horizon; ending the oldest reader
allows later maintenance to remove its dead physical index versions. This changes no syntax,
diagnostic code, wire contract or on-disk format.


## Storage decode failures (#1372)

A malformed confirmed stored record fails execution with the existing corruption diagnostic
and physical page/slot context. It is not a missing row, document or graph element. D1 confirms
the copy before decoding; this adds no syntax, SQLSTATE or format version. Valid data retains the same language results.

## Transaction control (#1540)

`START TRANSACTION`, `COMMIT` and `ROLLBACK` are standalone ISO statements, including over Execute.
`BEGIN [TRANSACTION]` is a standalone alias of START TRANSACTION (#1725, owner decision 2026-10-25).
Both use Snapshot; embedded callers retain typed Snapshot/ReadCommitted transaction APIs.
A failed explicit transaction refuses work until rollback. Named savepoints follow the contract above; transaction options,
EXPLAIN controls and multi-statement text are unsupported. ExecutePaths cannot control transactions.
WORK outside ROLLBACK TO, TRAN, READ ONLY/READ WRITE, isolation levels and deferrability retain CG00002;
the optional TRANSACTION word adds no transaction options. Keywords are case-insensitive,
comments may separate words, and one terminal semicolon is optional.

An idle open wire transaction holds the database writer lock once it has acquired it, until
COMMIT, ROLLBACK, disconnect, pool return or IdleTimeout (30 minutes by default). Keep transactions
short: an idle writer blocks other writers.

## Graph diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

## Model failure producer completion

GQL syntax and evaluation are unchanged. Engine state and result-access refusals carry the
[model producer diagnostics](../../Assimalign.Cohesion.Database.Graph/docs/DESIGN.md#model-failure-producer-completion);
the existing wire formatter includes the code once and keeps exception detail code-free.
The engine reports catalog failures through `DatabaseException.Diagnostics`.
No SQLSTATE mapping, protocol version or storage format is added.

The result-header size guard uses the same `CG02013` value-limit diagnostic as row-size
validation, retaining the existing limit detail and ExecutionFailure category. A synthetic
header regression exercises the guard directly through the existing runtime test seam;
ordinary projection admission and the 16 MiB cap are unchanged.

## Registered developer functions

Graph engine requests admit identifier calls registered in that engine builder's Functions
collection, including aggregate DISTINCT/ALL arguments. Disjoint argument-count overloads are
supported; same-count type overloads and scalar/aggregate name sharing are refused. Star is
still COUNT-only. Unknown deferred names retain CG00010 and unsupported registered arities are refused by planning with
CG05001; the default standalone parser keeps CG00010. Unexpected callback/contract failures
use CG05021, without altering native CG03003/CG02013 behavior. No window, HAVING, persisted
function catalog, new message or format version is added. OVER followed by parentheses is
recognized as unsupported WINDOW OVER (CK00001), even inside a custom call; over remains a
legal binding, label, alias or property name. Result-shape declarations participate
in pre-write admission and aggregate retained-state declarations in the statement memory budget.

Engine requests admit named calls and resolve them against the executing catalog. An unknown
name retains CG00010 but now fails during binding/execution: the wire category is ExecutionFailure,
and no StatementParseFailed event is raised. Standalone parsers retain unknown-name parse
diagnostics. This changes error categorization, with no frame-layout or protocol-version change.

ORDER BY alias result kinds resolve projection expressions in the saved incoming scope,
including Boolean and list aliases referenced beneath shadowing collection iterators (#1736).

Reduce propagates a conservative union of seed and body result kinds through accumulator
feedback. A union containing no Boolean is CG02013 in a predicate, and one containing no list
is CG02015 as a source, including empty inputs and EXPLAIN. CAST, function arguments and slice
bounds follow the same rule: planning refuses a union only when none of its kinds fits, and the
value decides otherwise. `CAST(reduce(a = [1], x IN [1] | 5) AS STRING)` is '5'. NULL has no kind,
so a column that is NULL in every operand of a composite is accepted wherever the literal NULL is.
Unknown kinds retain runtime validation. Reduce shape/type planning observes cancellation and a
fixed statement cap of 65,536 visited nodes or closure steps, with structured CG05026 on
exhaustion. This planning cap is independent of the execution memory/work limits.
