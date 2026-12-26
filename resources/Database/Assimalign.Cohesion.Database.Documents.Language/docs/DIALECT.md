# OQL SQL++ dialect

## Parse memory limit

`QueryParserOptions.ParseMemoryLimit` sets a positive byte count per statement. The default
is 64 MiB. The parser estimates the source copy, token list, tree and working collections
across all clauses. `CD05025` names the limit and marks the token that would exceed it.
The session stays usable. A parse reports at most 256 diagnostics.

The engine uses `StatementMemoryBudget`, with a floor of 1 MiB.
Parsing and execution have separate allowances.

These compact ASCII statements fit at the default limit. One more value in the same form
exceeds it. The counts measure parsing only.

| Statement without a terminator | Values | Statement bytes |
|---|---:|---:|
| `SELECT [1,1,...] FROM c` | 140,976 | 281,967 |
| `SELECT ['a','a',...] FROM c` | 171,185 | 684,755 |
| `SELECT a FROM c WHERE a IN (1,1,...)` | 140,974 | 281,976 |

## Savepoint execution conformance (#1726, XT-5)

The engine SavepointMatrixTests and client SavepointFailureWireTests extend the named-control
corpus across in-process, InMemory and TCP execution. They check failed-control policy,
incomplete-undo recovery with exact commits, live crash images, and disposal/pool return while
undo is admitted. Nested-name and statement-failure rules below are unchanged.

## Named savepoints (#1726, XT-4)

OQL accepts SAVEPOINT name, RELEASE [SAVEPOINT] name and ROLLBACK [WORK | TRAN | TRANSACTION]
TO [SAVEPOINT] name. SAVEPOINT and the TO SAVEPOINT form follow Couchbase
[SAVEPOINT](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/savepoint.html)
and [ROLLBACK TRANSACTION](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/rollback-transaction.html).
RELEASE and omission of SAVEPOINT after TO are Cohesion extensions. Names preserve decoded
identifier spelling and compare ordinally; double-quoted identifiers support doubled quotes.
Canonical rendering quotes the decoded name. All savepoint words remain contextual; the profile
adds three clauses. Unlike Couchbase's duplicate-name replacement, PostgreSQL duplicate stacking
is the owner-selected behavior. Ordinary Documents failures still abort the entire transaction
and retain CD04101; only whole ROLLBACK recovers them (owner, 2026-10-25). SET TRANSACTION remains
CK00001, as before.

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
the existing durable row/index operations; storage remains format 4. SavepointConformanceTests,
NamedSavepointTests and NamedSavepointWireTests are the parser, in-process and InMemory/TCP
conformance corpora. The named tests include injected undo failure, lock-wait wakeup and
counter-driven non-parallel races against root rollback/disposal; adapter tests cover copied
live crash images with and without the enclosing commit.

SQL operator isolation (#1721): shared tokenization of ::, separated/adjacent colons and
`~~*`, `!~~*`, #, ~, &, |, << and >> is unchanged. SQL bitwise forms and postfix
casts remain outside this language's scalar grammar;
Object-member colons retain their existing meaning.

## Text transactions (#1725)

In-process and wire Documents sessions accept `BEGIN [WORK | TRAN | TRANSACTION]`,
`START (WORK | TRAN | TRANSACTION)`, `COMMIT [WORK | TRAN | TRANSACTION]`, and
`ROLLBACK [WORK | TRAN | TRANSACTION]`. A start optionally takes
`ISOLATION LEVEL SNAPSHOT` or `ISOLATION LEVEL READ COMMITTED`. Snapshot is the default,
intentionally differing from Couchbase SQL++'s READ COMMITTED default. Bare BEGIN and explicit
SNAPSHOT extend the [SQL++ grammar](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/partials/grammar/tcl.ebnf#L9-L28).
Transaction words remain contextual, including implicit FROM and DML aliases named `savepoint`,
and each command returns Success with affected count zero.
Controls ignore supplied parameters, including duplicate names in a wire parameter object.
For ordinary wire statements duplicate names give CD01009 and fault an explicit transaction.
Syntax diagnostics take precedence over duplicate parameter names, since parsing identifies controls.

Commands use the session's existing transaction, including one begun through its C# API.
COMMIT or ROLLBACK without an open transaction gives CD04104. Nested BEGIN gives CK04004 and
aborts the existing transaction. A failed statement preserves CD04101 until rollback;
text ROLLBACK recovers the session. COMMIT on a faulted transaction gives CD04101 and ends it
without committing. Malformed text in a faulted transaction also preserves CD04101.
Wire command validation and response serialization failures also abort explicit work; a response
size failure retains CD05016 before later statements receive CD04101.
OQL CREATE/DROP COLLECTION/INDEX in an explicit transaction gives CD04105 and aborts it,
including conditional no-ops. C# collection operations retain their existing transaction contract.

A write that another transaction overtook gives CD04102 in a transaction at SNAPSHOT and aborts it.
Outside a transaction and at READ COMMITTED the statement begins again by itself on the new state, so
a function of the application that it calls can run twice.
SAVEPOINT, RELEASE and ROLLBACK TO follow the named-scope contract above; SET TRANSACTION
remains CK00001. EXPLAIN accepts no
transaction control. Unsupported isolation spellings are CD00002.

On InMemory and TCP, transaction controls run on the connection-owned session.
Ready follows Execute and Command, including statement failures. Pool return rolls
back active or faulted work and checks for idle status before reuse.

## Expression subqueries and EXISTS (#1731, OQ-Q1)

A parenthesized SELECT is an expression returning an array with zero, one or many elements;
there is no scalar-cardinality error. SELECT RAW and SELECT VALUE return projected values;
ordinary named SELECT projections return objects with the usual omitted-MISSING members.
A lone star retains object roots; a nonobject root is wrapped under `document`, so ordinary
subquery elements remain objects. Star results deliberately follow this engine's top-level
SELECT-star shape instead of Couchbase's alias-keyed form. Top-level SELECT star keeps its
existing stored-value rule. RAW/VALUE MISSING
becomes a null array element. FROM remains required in every SELECT. Subqueries may nest and
appear in SELECT projections, WHERE, GROUP BY, HAVING, ORDER BY, function arguments, constructors,
CASE, comprehensions, quantified predicates and UNNEST operands. Each nested query has its own
metadata, grouping and binding scope. See the pinned
[SQL++ subquery contract](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/subqueries.adoc#L26-L68).

`EXISTS expression` returns TRUE for a nonempty array, FALSE for an empty array, MISSING for
MISSING, and NULL for NULL, scalars or objects. NOT EXISTS composes with ordinary negation.
`EXISTS (SELECT ...)` reads its subquery up to the first row. ORDER BY has no effect in it, and an
error that only a later row or a sort key would raise is not raised. A LIMIT 0 and an OFFSET count.
A subquery with GROUP BY, an aggregate, a window or a set operation still reads all of its input and
computes its sort keys.
EXISTS binds below IS presence tests, IS [NOT] DISTINCT FROM, CONCAT (`||`) and arithmetic,
and above IN, BETWEEN, LIKE, comparisons,
NOT, AND and OR. Thus `EXISTS x IS NULL` means `EXISTS (x IS NULL)`, while `EXISTS a = TRUE`
means `(EXISTS a) = TRUE` and `NOT EXISTS x AND y` means `(NOT (EXISTS x)) AND y`. These
boundaries follow the [Couchbase precedence block](https://github.com/couchbase/query/blob/6d40d1dd24e256588af2ff5bf6627ca76135397c/parser/n1ql/n1ql.y#L389-L409).
IS now binds tighter than comparisons and the operands of IN, BETWEEN, LIKE and ESCAPE.
This changes earlier OQL results: with n = 1, 2, 3, WHERE n = 1 IS NOT NULL formerly admitted
all three rows; it now means n = (1 IS NOT NULL) and admits none. The adopted SQL++ results
include FALSE for 1 = NULL IS NULL and 2 BETWEEN 1 AND 3 IS NOT NULL, NULL for
1 IN [1] IS NULL, and FALSE for 2 BETWEEN 1 IS NOT NULL AND 3. Parenthesize an entire
predicate before IS when that predicate's result is the intended operand.

The full supported expression precedence, tightest first, is below. Parentheses override it;
CASE, constructors, comprehensions and quantifiers delimit their contained expressions.
OQL retains its shared comparison/predicate tier; the adopted Couchbase boundary puts IS above
all of that tier. ESCAPE is a suffix of LIKE and parses its value with the same operand rule.

| Precedence | Operators | Grouping |
| --- | --- | --- |
| 1 | Steps into a value: .name, [n] and [a:b] | Left |
| 2 | Unary + and - | Right |
| 3 | * / % | Left |
| 4 | + - | Left |
| 5 | String concatenation: &#124;&#124; | Left |
| 6 | IS [NOT] NULL/MISSING/VALUED; IS [NOT] DISTINCT FROM | Left |
| 7 | EXISTS | Right |
| 8 | = != <> < <= > >=; [NOT] IN; [NOT] BETWEEN; [NOT] LIKE with optional ESCAPE | Left |
| 9 | NOT | Right |
| 10 | AND | Left |
| 11 | OR | Left |

The string operator &#124;&#124; is an addition in #1731 and uses the existing CONCAT function
and its literal-kind validation. Two strings concatenate; MISSING wins over NULL, NULL propagates,
and a wrong-kind stored value yields NULL. Incompatible literal numbers, arrays and objects give
CD05001 at planning. No implicit string conversion occurs. IS [NOT] DISTINCT FROM is also an addition in #1731. It
handles top-level NULL/MISSING explicitly and otherwise uses SQL++ equality, following
[Couchbase func_distinct.go:51-73,134-156](https://github.com/couchbase/query/blob/6d40d1dd24e256588af2ff5bf6627ca76135397c/expression/func_distinct.go#L51-L156).
For either distinctness operator, two MISSING operands or two NULL operands are not distinct;
one MISSING or one NULL against another kind is distinct. Valued inputs use structural equality:
IS DISTINCT FROM is FALSE only for definite equality, while IS NOT DISTINCT FROM returns the
underlying equality result (including NULL for arrays whose element comparison is unknown).
The conformance matrix covers MISSING, NULL, numbers, strings, arrays, objects and null elements.
WITHIN remains a named CK00001 deferred form. The truth table follows
[Couchbase coll_exists.go:40-53](https://github.com/couchbase/query/blob/6d40d1dd24e256588af2ff5bf6627ca76135397c/expression/coll_exists.go#L40-L53).
The retired ODMG EXISTS binding quantifier remains a named CK00001 refusal.

`value [NOT] IN (SELECT RAW ...)` uses existing array IN semantics. VALUE is accepted as RAW's
existing synonym. A direct SELECT without RAW/VALUE in this position gives CD00014 at SELECT.
This conservative guard is deliberately narrower than Couchbase (owner sign-off, 2026-11-02);
an extra pair of parentheses denotes an ordinary expression in the existing value-list grammar.
MISSING on the left propagates MISSING; NULL on the left remains NULL, even for an empty array.
A match wins over null elements; an unmatched null element yields NULL. Nested RAW MISSING rows
become null elements before membership testing, matching the existing RAW result rule.

Nested plans execute on the outer statement's operation, fixed snapshot, parameters, frozen
function catalog, transaction clock, cancellation token and retained-memory counter (CD05018).
They see the transaction's earlier writes. Deterministic uncorrelated results cache lazily by AST
identity for that statement. NOW_STR/NOW_MILLIS and every registered developer callback disable
caching, including when nested further inside the query. Their plans still bind only once per
statement. An unreached CASE, AND/OR or lazy conditional argument performs no nested execution,
consumes no nested work or retention, invokes no callback and raises no runtime error. Static
parameter, numeric, name, metadata and grouping validation still applies to every branch.

Cached deterministic arrays remain retained until the statement exits. Uncached arrays belong to
the evaluating expression or row: predicates release them immediately, while projection, grouping,
UNNEST and ordering consumers clone and charge the values they retain. Filter-only nested retention
is constant across outer rows. Arrays and output projection clones own their JSON independently.
Quantifiers and other per-element filters release discarded correlated results after each iteration,
while preserving the input collection and statement caches. IN-list operands, CASE conditions and
skipped conditional arguments have the same scratch lifetime. Object construction retains live
member values until serialization and releases discarded expression scratch per member.
Object constructors, array constructors, ARRAY and FIRST keep their returned value charged until
the enclosing consumer releases it at its iteration or row boundary.
Nested source rows, results, scratch and arrays share the existing
memory budget. A conservative reservation precedes array serialization and then shrinks to its
measured representation. Cancellation or failure releases all nested reservations. EXPLAIN binds
without executing and shows each SubqueryExpression, owning clause/span, nested access plan and
`cached_for_statement` or `per_evaluation` policy, plus captured names in `correlation`. Plans are statement-local and rebuilt on the
next execution, including a reused request after CREATE/DROP INDEX.

Every source has one binding name: its explicit alias, otherwise its collection name (#1767).
A system source uses its last segment as written: cohesion_schema.indexes binds indexes,
and COHESION_SCHEMA.INDEXES binds INDEXES. Quoted stored collection names stay opaque, including
dots; only reserved system sources use their last segment. This name has the same meaning in ordinary and
nested SELECTs, DML targets and values, RETURNING, grouping, DISTINCT, ORDER BY, index analysis
and EXPLAIN. Thus items.g in FROM items reads g, and items alone is the whole source value.
A field named after its own collection is reachable as items.items.g or through an explicit alias
(for example, d.items.g in FROM items d). An alias takes precedence over a same-named field,
following the pinned [SQL++ implicit-alias rule](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/from.adoc#L478-L484).
Own and captured paths use the same normalization: SELECT items.g FROM items GROUP BY g,
SELECT DISTINCT g FROM items ORDER BY items.g and SELECT RAW g FROM items ORDER BY items.g
all execute with g semantics. UPDATE items SET items.g = 1 writes g; SET items = 1 is root
replacement and fails with CD02016. CREATE INDEX paths remain document-relative: the collection
name is not an alias in index keys. ON items(items.g) indexes the document's field items.g,
reached by WHERE items.items.g = 9; WHERE items.g = 9 means g and uses an index on (g).
DISTINCT ARRAY source paths follow the same rule; projection and WHEN paths remain relative to
the element variable. Couchbase uses a [keyspace formalizer for index keys](https://github.com/couchbase/query/blob/6d40d1dd/algebra/index_create.go#L93-L95),
which maps the keyspace to SELF without registering its name as an alias
([formalizer.go:24](https://github.com/couchbase/query/blob/6d40d1dd/expression/formalizer.go#L24),
[181-182](https://github.com/couchbase/query/blob/6d40d1dd/expression/formalizer.go#L181-L182),
[478-479](https://github.com/couchbase/query/blob/6d40d1dd/expression/formalizer.go#L478-L479)).
The [identifier evaluates as a document field](https://github.com/couchbase/query/blob/6d40d1dd/expression/identifier.go#L71-L87);
sarging keeps index-key fields distinct from query aliases
([formalizer.go:361-378](https://github.com/couchbase/query/blob/6d40d1dd/expression/formalizer.go#L361-L378),
[481](https://github.com/couchbase/query/blob/6d40d1dd/expression/formalizer.go#L481)).
Use PATH and PATHS in COHESION_SCHEMA.INDEXES to read the document-relative keys
when recreating an index with CREATE INDEX.
META on an UNNEST variable, comprehension variable or unknown name is refused with CD05001
before evaluation. A standalone ORDER BY projection alias keeps precedence, including
SELECT x AS items FROM items ORDER BY items.
Ordering by the local META identity alone needs no sort, and EXPLAIN shows
`ordering=META().id ASC; sort=elided`. A source alias or UNNEST variable that reuses a captured name
still obeys its own query's grouping restrictions. Complete group keys are matched before descending
into their subqueries at every depth.
In ORDER BY only a standalone projection alias substitutes its projection. Direct paths inside
other expressions resolve through row and outer bindings; nested SELECTs inside ORDER BY can
capture projection aliases. Their own lexical variables retain precedence over those aliases.

Correlated subqueries capture outer FROM/UNNEST, group and comprehension bindings, and outer
projection aliases in ORDER BY. Inner declarations shadow outer names by ordinal spelling.
An unqualified field binds to the inner source.
Outer captures are constant within each invocation of an inner grouped query, including its
projection, HAVING and ORDER BY; local fields still require the normal grouping rules.
Every enclosing grouped scope also checks the capture: group keys and group bindings are visible,
while an ungrouped source path gives CD05001 just as a direct reference does. The enclosing
aggregate's row inputs may capture source fields; GROUP AS is unavailable in those inputs (CD01031).
Inner aggregates do not restore an enclosing query's hidden fields. This follows SQL++'s
[grouped-object visibility](https://docs.couchbase.com/server/7.6/n1ql/n1ql-language-reference/groupby.html#group-as-clause).
A captured path is never the key of a local index and proves no local order. Its value limits the
ids and index entries that a run reads, see
[Values of an outer document](#values-of-an-outer-document).
Only local-source META().id / META(local_alias).id orders without a sort; ordering by captured
metadata keeps ascending inner document identity for equal keys. Metadata equivalence includes its
receiver.
Repeated subquery group keys must also capture the same bindings; matching text alone does not
prove grouping when a comprehension or quantifier shadows an enclosing name.
META(outer_alias).id/version follows a captured stored source's identity. Captured expression,
derived and local-value bindings have no stored identity and return NULL for metadata.
A nested `FROM d.items AS i`, or `FROM d AS i`
where d is an explicit outer alias, iterates that outer value per row. A bare FROM items under
an implicit outer items continues to name the collection; under an explicit outer items it
correlates to that value. The same distinction applies to implicit versus explicit JOIN/NEST
collection bindings and inferred UNNEST and FROM-expression names, including grouped captures.
For example, UNNEST tags leaves an inner bare FROM tags naming the collection; UNNEST tags AS tags
allows that inner FROM to iterate the outer value. Explicit paths can capture either kind of name.
The parser retains inferred-name provenance following Couchbase's explicit-only alias registration
([from_unnest.go:132-133](https://github.com/couchbase/query/blob/6d40d1dd/algebra/from_unnest.go#L132-L133),
[from_expression.go:229-230](https://github.com/couchbase/query/blob/6d40d1dd/algebra/from_expression.go#L229-L230))
and [HasAlias lookup](https://github.com/couchbase/query/blob/6d40d1dd/algebra/from_expression.go#L124-L131).
This follows the [Couchbase correlation and scope contract](https://docs.couchbase.com/server/7.6/n1ql/n1ql-language-reference/subqueries.html).
Qualified stars (`d.*`) retain their CK00001 refusal outside joined SELECT projections; see
[key JOIN and NEST](#key-join-and-nest-1732-oq-j1).

Subqueries execute in UPDATE/DELETE predicates, SET and VALUES expressions, INSERT/UPSERT SELECT
sources and RETURNING. VALUES has no destination row to capture: a subquery referring to its
destination binding without a local declaration is refused during planning with CD01036. Local
aliases and comprehensions may shadow that name, and a bare FROM may read the destination collection.
A bare FROM naming an explicit destination alias is also refused with CD01036, including in nested
subqueries, unless an enclosing local binding shadows that alias. Direct VALUES document paths
remain invalid with CD05001, whether or not another member contains a subquery.
Every nested read sees statement-start data, including writes from earlier
statements in an explicit transaction, and excludes this statement's writes. Mutation predicates,
values and SELECT inputs finish staging before writes. RETURNING with subqueries also stages
before writes, using post-images and versions reserved from the existing durable allocator;
the eventual writes use those same versions. An aborted statement may leave allocator gaps.
No correlated result is memoized across outer rows.

`StatementWorkBudget` defaults to 10,000,000 reached expression evaluations for statements using
subqueries or expression sources. All depths share the counter, including outer expressions and
cache hits; skipped expressions consume nothing. Exhaustion gives located CD05020 and rolls back
the statement. The existing StatementMemoryBudget and cancellation apply at every depth.

Complete projections on both execution paths are limited to 256 serialized JSON levels.
RAW/VALUE and lone stars have no enclosing row object and allow 256 value levels. Named columns
and stars beside other columns allow 255, reserving one level for the row object. This also
checks developer-function JSON. Excess depth gives located CD05015; the row writer applies the
same diagnostic as a last defence, preserving the connection after a terminal Failure.
Subquery expressions are known arrays for the literal-array function-kind rule: LENGTH, ABS
and CONCAT reject them with CD05001 during planning. Constructors and ARRAY/FIRST retain
in-order evaluation, serialization and failure reachability on both execution paths. This run adds no disk,
protocol, frame or capability version. InMemory, TCP and NativeAOT use the ordinary JSON cells.

### Steps into a value (#1817)

A step reads one part of the value in front of it. It follows a name, a parameter, a literal, a
call, a constructor, a comprehension, CASE, a parenthesized expression or a subquery. Steps
chain from left to right, and every operator applies to the result of the chain: -a[0] negates
the element.

| Step | Value |
| --- | --- |
| .name or ['name'] | The member of an object. MISSING when there is no such member or the value is no object |
| [n] | The element at position n of an array. The first position is 0, and a negative position counts from the end. MISSING when there is no such element or the value is no array |
| [a:b] | The elements from position a up to, but not including, position b. A bound that is left out stands for that end of the array. MISSING when the value is no array |

```sql
SELECT o.id, o.lines[-1].price, o.lines[$first:$first + 10]
FROM orders o
WHERE (SELECT RAW COUNT(*) FROM o.lines l WHERE l.open)[0] > 2;
```

A position is any expression. A MISSING position gives MISSING. NULL, a number with a fraction
and any other value give NULL when the value in front is an array. A slice does not shorten its
bounds to fit: a bound outside the array, or a start after the end, gives MISSING. Equal bounds
give an empty array, except that a slice without an end needs an element at its start, so [3:]
of three elements is MISSING. These rules follow Couchbase
[nav_field.go](https://github.com/couchbase/query/blob/6d40d1dd24e256588af2ff5bf6627ca76135397c/expression/nav_field.go),
[nav_element.go](https://github.com/couchbase/query/blob/6d40d1dd24e256588af2ff5bf6627ca76135397c/expression/nav_element.go)
and [nav_slice.go](https://github.com/couchbase/query/blob/6d40d1dd24e256588af2ff5bf6627ca76135397c/expression/nav_slice.go)
with two exceptions. What is no array has no elements, so a slice of it is MISSING where Couchbase
gives NULL. A step after a slice reads the array that the slice gives: a[:].f is MISSING, and
ARRAY x.f FOR x IN a END collects f, where Couchbase reads f of every element.

A subquery is an array, so [0] reads its first row and .name on it is MISSING. Text directly in
the brackets is a member name. A projection, a FROM expression, UNNEST and the source of MERGE
without an alias take the name of the last member. After an element or a slice, FROM, UNNEST and
MERGE need an alias. A value takes at most 128 steps beside the fixed steps of a path (CD00005).
[*] and an empty pair of brackets are refused with CD00002.

A grouped select can read a part of a key: after GROUP BY o.lines it may use o.lines[0], o.lines[-1]
and FROM o.lines[0], and after GROUP BY o every field of o. The steps read the value of the key, so
they give MISSING where the key has no such part. With GROUP BY o.lines AS l, l[0] is the same
value. META(o).id is no field of o and needs a key of its own.

An assignment target, UNSET and an index key name a place in the document. Their paths take
member names and nonnegative integer positions only. (a.b).c is the path a.b.c, so an index on
that path serves it. No index serves an element at a computed or negative position, or a slice.

## Key JOIN and NEST (#1732, OQ-J1)

The executable key-only ANSI spelling is:

~~~sql
SELECT META(a).id AS parent, b.*
FROM parents AS a
LEFT OUTER JOIN children AS b ON META(b).id = a.childId
~~~

Each binding is [INNER] JOIN, LEFT [OUTER] JOIN, [INNER] NEST or LEFT [OUTER] NEST.
Bindings execute left to right and may interleave with UNNEST. The right-hand source must be a
stored collection in this database. ON must be exactly META(rightAlias).id = keyExpression;
parentheses are allowed. The key expression sees earlier sources and lexical outer captures,
including scalar functions, parameters and subqueries. A self or forward source reference gives
CD01035. Unqualified key fields address the initial FROM value; a field whose name collides with
a self or later source alias must be qualified with its earlier source alias.
General ON predicates, reversed equality, ON KEYS, expression/derived right-hand
sources, comma joins and joins on UPDATE/DELETE remain named CK00001 refusals.
INSERT/UPSERT SELECT and expression subqueries may contain the supported SELECT joins.

FROM and JOIN/NEST collections may omit aliases; their names become implicit aliases.
UNNEST may infer its alias from the last member name. AS is optional for explicit collection,
JOIN/NEST and UNNEST aliases; existing expression FROM rules still apply. All explicit and implicit
names are ordinal and unique within the SELECT (CD00010; CD01023 for direct ASTs).
FROM items JOIN items ON ... and FROM items UNNEST tags items therefore repeat items.

Keys are ordinal strings, NULL or MISSING. Other values, including arrays, give located CD02028;
key lists are outside this scalar-key subset. INNER JOIN drops unmatched inputs; LEFT JOIN binds
MISSING. NEST binds a one-element array when matched. The unmatched lookup-NEST table is:

| Key | INNER NEST | LEFT NEST binding |
| --- | --- | --- |
| Existing string | One row | One-element array |
| Absent string | No row | Empty array |
| NULL or MISSING | No row | MISSING |

This follows the pinned [ANSI key equality](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/join.adoc#L106-L123),
[LEFT JOIN missing binding](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/join.adoc#L1034) and
[lookup-NEST unknown-key table](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/nest.adoc#L307-L335).

META(alias).id/version retains each stored document's identity, independent of JSON properties.
Unmatched JOIN metadata is MISSING. Expression/derived sources and NEST arrays have no single
document identity, so their metadata is NULL; an unknown-key LEFT NEST binding is MISSING.
META() is ambiguous in a joined SELECT and gives CD01035. META on UNNEST and comprehension
variables remains invalid, including when a local UNNEST shadows a captured source name.
Bindings take effect in declaration order, after evaluating their own input/key expression.
JOIN and NEST aliases replace captured names with their local metadata behavior. Grouping,
captures and ORDER BY projection aliases keep their existing scope rules. Unqualified ordinary
field paths continue to address the initial FROM value.

SELECT * yields a synthetic object keyed by the explicit or implicit FROM alias and every JOIN/NEST/UNNEST
alias; MISSING members are omitted and NULL members remain. A top-level qualified star (b.*)
is supported in ungrouped joined SELECT projections and yields that alias's value, using the existing bare
result mode when it is the sole projection. Non-join qualified stars retain their existing refusal.
Join queries support grouping, GROUP AS, HAVING, DISTINCT, ordering and paging, and execute inside
correlated subqueries. Equal sort keys retain input source order. Nonblocking joins apply paging
before projection and infer dynamic headers from the selected window, as expression sources do.

All lookups use the current operation and its snapshot. The statement caches both hits and misses
by collection identity and ordinal key, across chains and subqueries. Its least-recently-used cache
is limited to one eighth of StatementMemoryBudget (8 MiB of the default 64 MiB grant).
Eviction releases an entry and its NEST array; an evicted key is looked up again with FindDocument
in the same operation and snapshot. Oversized entries bypass the cache. Current rows and rows
held for ordering or grouping keep independent charges until their owners release them. Cached
content and NEST arrays, dictionary entries and key strings count against StatementMemoryBudget and
make room when the rows need it. Lookup attempts, cache hits and NEST materialization also consume
StatementWorkBudget (CD05020). No lookup opens a session operation or calls public GetAsync.
LIMIT 0 and EXPLAIN perform static validation without document lookups. EXPLAIN exposes KeyJoin,
LeftKeyJoin, KeyNest and LeftKeyNest, with the collection, alias, snapshot lookup and cache policy.
There is no disk or wire version change.

A condition on a joined document limits what is read of the source that names it, when an index
finds both. With an index on `children (name)` and one on `parents (childId)`, this statement reads
the children with the name and their parents, and no other parent:

~~~sql
SELECT META(a).id AS parent
FROM parents AS a
LEFT JOIN children AS b ON META(b).id = a.childId
WHERE b.name = 'x'
~~~

The condition is an AND term that compares a value of the joined document with constants, by a
comparison, BETWEEN, IN or LIKE. A parent that is not read raises no error, also when its key gives
CD02028 elsewhere. EXPLAIN shows DeferredAccess with the ids of the children below it. The
[engine design](../../Assimalign.Cohesion.Database.Documents/docs/DESIGN.md#ids-of-a-joined-document)
describes when the list is used.

Joined ordering retains an explicit sort; EXPLAIN index candidates name key_join_requires_sort.
An array-only direct AST supplied through Bindings retains the ordinary UNNEST representation.

## Derived and expression FROM sources (#1731, OQ-Q2)

`FROM (SELECT ...) [AS] alias` requires an alias (CD00015 if absent). AS is optional,
following [from.adoc:276-282](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/from.adoc#L276-L282).
`FROM expression AS alias` accepts arrays, parameters, constructors, functions,
operators and subqueries. Generic-expression AS is required when supplying an explicit alias,
as [from.adoc:409-416](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/from.adoc#L409-L416)
specifies. An unnamed expression must have an implicit field name; literals, arrays and parameters
therefore require an explicit alias (CD01033), matching
[Couchbase from_expression.go:159-163,244-252](https://github.com/couchbase/query/blob/6d40d1dd24e256588af2ff5bf6627ca76135397c/algebra/from_expression.go#L159-L163).
An ordinary bare identifier remains a collection source. Database-qualified collection names
remain unsupported. Nested paths may capture an outer alias.
Other free source identifiers give CD01034, including under LIMIT 0. A source has no implicit
input-row scope; comprehension-local variables remain available. This follows
[formalizer.go:474-479](https://github.com/couchbase/query/blob/6d40d1dd24e256588af2ff5bf6627ca76135397c/expression/formalizer.go#L474-L479).

The documentation's [generic expression terms and mixed-value example](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/from.adoc#L391-L437)
allow JSON scalar, object and array values. The precise NULL/MISSING behavior follows
[ExpressionScan, scan_expression.go:136-153,249-250](https://github.com/couchbase/query/blob/6d40d1dd24e256588af2ff5bf6627ca76135397c/execution/scan_expression.go#L136-L153):

| Value | Input rows |
| --- | --- |
| Array | One row per element, in array order; an empty array has zero rows |
| Object | One row containing the complete object |
| Number, string or Boolean | One row containing the scalar |
| NULL | One NULL row |
| MISSING | Zero rows |

Derived sources consume the inner SELECT's rows directly. RAW/VALUE exposes each projected
value, including NULL for a RAW/VALUE MISSING; named projections expose objects with MISSING
members omitted. The alias names the complete row, and unqualified fields address its object
members. WHERE, GROUP BY and aggregates, group aliases/GROUP AS, HAVING, ORDER BY, DISTINCT,
LIMIT/OFFSET, UNNEST over source fields and further derived nesting all compose normally.

`SELECT *` on these sources produces an object keyed by the source alias (and subsequent UNNEST
bindings), following [selectclause.adoc:112-121](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/selectclause.adoc#L112-L121).
For example, `SELECT * FROM [1] AS v` produces `{"v":1}`. Stored collection stars retain their
existing shape, including when that stored SELECT supplies a derived source. META().id/version
and META(alias).id/version return NULL for expression and derived rows, which have no stored
identity; metadata explicitly projected inside the stored inner SELECT remains ordinary data.
This follows [META formalization, formalizer.go:506-521](https://github.com/couchbase/query/blob/6d40d1dd24e256588af2ff5bf6627ca76135397c/expression/formalizer.go#L506-L521) and [func_meta.go:167-192](https://github.com/couchbase/query/blob/6d40d1dd24e256588af2ff5bf6627ca76135397c/expression/func_meta.go#L167-L192).
The existing restrictions on META's argument, member and grouping placement still apply.

A source is evaluated once when its cursor is reached. After eager static validation, LIMIT 0
returns no rows with planned column names and types before opening any stored, system,
expression or derived source, including with ORDER BY, DISTINCT, grouping or aggregates.
No source, predicate, projection or callback runs; an inner derived SELECT's own zero limit
has the same rule. Simple derived SELECTs stream one row at a time, so outer LIMIT 1 pulls one
matching inner row and disposes the inner cursor immediately. Paging precedes projection on this path; dynamic headers
are inferred over the selected window. Grouping, DISTINCT and ORDER BY retain the rows they
must re-read, under the shared CD05018 memory budget. Outer ORDER BY sorts; it consumes no
inner index-order guarantee. EXPLAIN includes DerivedSource/ExpressionSource and nested plans.
All levels share the operation, snapshot, function catalog, work/memory bounds and cancellation.
Correlated sources are evaluated per outer row. INSERT/UPSERT SELECT accepts both source forms.
Scalar key JOIN/NEST may follow either source form; see [key JOIN and NEST](#key-join-and-nest-1732-oq-j1).
General ON predicates, ON KEYS, expression/derived right-hand sources and comma joins retain
named CK00001 refusals. No format or wire
version changes are required.

## MERGE (#1804)

MERGE accepts a lookup key or an ANSI key equality. It accepts at least one action, each at most
once, in UPDATE, DELETE, INSERT order. [Couchbase MERGE grammar](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/partials/grammar/dml.ebnf#L45-L114).

```sql
MERGE INTO targets [AS t] USING sources [AS s] ON [PRIMARY] KEY s.key
  WHEN MATCHED THEN UPDATE SET t.n = s.n UNSET t.old WHERE s.enabled
  WHEN MATCHED THEN DELETE WHERE t.deleted
  WHEN NOT MATCHED THEN INSERT s WHERE t IS MISSING
  RETURNING RAW t;

MERGE INTO targets t USING [{key:'a', n:2}] AS s ON META(t).id = s.key
  WHEN NOT MATCHED THEN INSERT (KEY s.key, VALUE s) WHERE t IS MISSING;
```

The brackets in the first header denote optional syntax. Sources are a keyspace, an aliased
parenthesized query (including compounds), or an expression. Generic expressions require AS
before their alias; an expression that ends with a named member can supply it implicitly.
Collections use the same implicit names as SELECT, including the final segment of a reserved
system source.
Aliases are ordinal and must differ; duplicate implicit or explicit declarations give CD00010
in text and CD01023 in a direct AST. A subquery requires an alias (CD00015 in text).
Bare MERGE aliases cannot be keys, options, limit, offset or use, or a word starting a
JOIN, NEST or UNNEST clause (including LEFT/INNER forms); use AS and a quoted identifier
for those names. Generic expression aliases require AS even when a bare name is written.

ON KEY binds only the source. ANSI ON sees both names and is restricted to the written
META(target).id = expression shape; reversed equalities and general predicates receive one
CK00001. The key expression must be computable from the source before lookup; a target-dependent
key, including a correlated subquery capturing the target, receives CK00001. UPDATE values and
WHERE, and DELETE WHERE, see both sides. INSERT key, value and WHERE see the source and a
MISSING target binding, including MISSING target metadata. RETURNING keeps ordinary target-image
field and META() binding; source references remain CK00001 until their scope is established.
Lookup INSERT inherits the ON KEY value. ANSI INSERT requires explicit KEY and VALUE expressions.
Omitting either receives CK00001. Outside nested SELECTs and RETURNING, value paths must
name a visible source, target or local expression variable. Unqualified field resolution remains
CK00001. META requires an explicit visible binding; its unqualified form outside RETURNING stays
CK00001. Expression and derived source metadata retain the existing NULL rule. An unavailable ON KEY
target binding or invalid META receiver gives CD01040. UPDATE destination paths keep existing target-
relative SET/UNSET rules, including CD02016 and CD01017; a source-prefixed destination is invalid.

LIMIT, OFFSET, OPTIONS, USE INDEX, USE KEYS, join hints and source joins remain one CK00001.
A system target receives CD04004. Missing, repeated or out-of-order actions receive CD00002;
an invalid direct AST form/action/source receives CD01039. Expression nesting retains the parser
limit. Both the complete MERGE tree and the parser recursion needed by its fully grouped canonical
text stop at 128 levels with CD00005. Prefixes consume two canonical levels (63 fit; 64 refuse),
while 127 left-associated binary terms fit. Long action lists stop at the first repetition or
ordering violation.

OqlMergeExpression.ToString renders canonical syntax that reparses to the same tree shape.
Array-form IN keeps its precedence-four operand distinct from an IN value list, including
arithmetic, prefixes and IS tests. The reserved system collection names render with
qualification; a user name such as "COHESION_SCHEMA." remains one quoted identifier.
The MERGE constructors reject null required members and null mutation-list elements and take
read-only snapshots of the SET/UNSET lists. Parse recovery returns a renderable empty expression
instead of an incomplete MERGE. The executable profile advertises MERGE.
MERGE remains contextual: SELECT merge.x FROM c merge parses. A nested MERGE statement in an
expression retains its single CK00001 refusal. EXPLAIN MERGE validates bindings and describes
Merge, its source plan, KeyLookup or KeyJoin access, ordered MergeUpdate/MergeDelete/MergeInsert
actions and RETURNING. It does not evaluate source/action expressions, perform key probes, read
documents or write. Source plans retain their collection/derived/expression operators.

Each source row matches against the statement snapshot. Only an ordinal string can identify a document.
A missing document, NULL, MISSING or another key type takes the not-matched branch. An action
WHERE must be true before its values are evaluated. An absent action contributes zero.

| Target at statement start | Action WHERE results | Effect |
| --- | --- | --- |
| Present | Only UPDATE qualifies | Apply SET/UNSET to the original image |
| Present | Only DELETE qualifies | Delete the original document |
| Present | Both qualify | Fail with CD01046 |
| Present | Neither qualifies | Skip the row |
| Absent | INSERT qualifies | Insert using the lookup key or the explicit ANSI KEY |
| Absent | INSERT absent or filtered out | Skip the row |

Two selected matched actions for one identity give CD01046, including actions selected by
different source rows. Two selected inserts with the same destination give CD05023. A selected
insert requires a nonblank string key (INSERT's CD02008). A staged insert stays invisible to
subsequent source rows. The duplicate checks follow Couchbase's nonlegacy execution.
Cohesion treats unknown lookup keys as misses, evaluates the insert WHERE before the explicit
key, and propagates expression errors through ordinary OQL statement failure.
[Couchbase MERGE execution](https://github.com/couchbase/query/blob/6d40d1dd24e256588af2ff5bf6627ca76135397c/execution/merge.go#L340-L598).

The affected count sums updates, deletes and inserts. RETURNING projects the updated or
inserted post-image and the deleted pre-image. Subqueries in those expressions still read the
statement snapshot. MERGE uses the ordinary RETURNING preflight and wire completion. Failure
or cancellation rolls back every write, including index maintenance. A failed statement in an
explicit transaction aborts the whole transaction.

## RETURNING (#1727)

INSERT and UPSERT (VALUES or SELECT), UPDATE, DELETE and MERGE accept a final
`RETURNING expr [AS alias], ...`, `RETURNING RAW expr` or `RETURNING VALUE expr`.
RAW and VALUE are synonyms for exactly one unwrapped expression without an alias or star.
A lone `RETURNING *` returns the complete image, preserving its stored UTF-8 bytes.
Named expressions follow SELECT's output-name, duplicate-name, type and MISSING/NULL rules;
RAW/VALUE converts a top-level MISSING to JSON null. ELEMENT is not a synonym.

DELETE projects the pre-image and its old metadata. UPDATE projects the stored post-image;
INSERT/UPSERT project the stored post-image and newly allocated durable version. The target
alias, or collection name when no alias is supplied, binds that image, including META().id
and META([binding]).version. INSERT/UPSERT SELECT source bindings do not escape into RETURNING.
Scalar functions, parameters, predicates, CASE, constructors and subqueries are accepted;
aggregates remain unavailable here. RETURNING subqueries read the statement-start snapshot,
staged before the writes (#1731). Parameters and expression contexts are checked even for
zero affected documents. A directly constructed AST with an empty RETURNING output name gives
CD01026 before mutation (empty quoted labels in text retain CD00002). EXPLAIN validates RETURNING and describes Returning/ReturningValue
without reading documents, invoking projection callbacks or performing writes.

Each affected document produces one row. INSERT/UPSERT retain VALUES or final SELECT source
order; UPDATE/DELETE retain ordinal document-ID order. When the field itself is named returning, expression continuations such as
`RETURNING returning + 1 AS x` take precedence over an implicit target alias. Use explicit
`AS returning` to disambiguate a target alias before a unary projection. There is no independent RETURNING sort,
paging or DISTINCT. A zero-match write returns an empty result with projection metadata and
an affected count of zero. Without RETURNING, write commands retain their count-only results.

Every projection executes before the statement transaction completes. A failure or cancellation
rolls back the statement; in an explicit transaction the existing whole-transaction abort rule
applies. No partial RETURNING result reaches the caller. Returned JSON values own their data.
`DocumentDatabaseEngineOptions.StatementMemoryBudget` defaults to 64 MiB and must be positive.
RETURNING charges retained row/array storage, scalar values, JSON clones (128 bytes plus UTF-8
length plus 12 bytes per token), and preserved whole-image bytes once per representation to
this per-statement budget; exhaustion gives CD05018 at the clause span
and rolls back the writes. Serialized rows are preflighted in the same transaction: the existing
CD05016 covers the 16 MiB frame cap, and CD05019 covers values deeper than 256 levels including
the named projection wrapper. This is a retained-result estimate, not a managed-heap measurement.
SELECT source and group staging share this counter; UPDATE, DELETE, INSERT and UPSERT pending buffers share it too (#1755). Pending-buffer exhaustion refuses with CD05018 before any write, including INSERT/UPSERT SELECT; all reservations release on every exit.
An over-deep array/object constructor gives CD05015 naming RETURNING at its expression span;
other serialization failures retain their own diagnostic identity.

Complete carries the result and affected counts. RETURNING reports two equal nonnegative counts.
Read-only queries report an affected count of -1. An autocommit write may have committed
before a connection failure. A disconnect rolls back explicit uncommitted work.

The image/projection basis follows Couchbase's [INSERT RETURNING](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/insert.html#returning-clause),
[UPDATE](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/update.html#returning-clause)
and [DELETE](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/delete.html#returning-clause).
Cohesion additionally requires transactional rollback on projection failure. RavenDB's reference
`src/Raven.Server/Documents/Patch/PatchDocumentCommand.cs:354-356` conditionally returns
ModifiedDocument; the same clone was inspected for this post-image precedent.

## Aggregate quantifiers and native aggregates (#1729, OQ-G1)

COUNT, SUM, AVG, MIN, MAX, ARRAY_AGG, BOOL_AND, BOOL_OR, aggregate EVERY, STDDEV and VARIANCE
accept one expression with an optional ALL or DISTINCT inside the parentheses. Omitted ALL
includes every admitted input. DISTINCT uses grouping equality: numeric 1 and 1.0 are equal,
strings compare ordinally, arrays compare by elements and objects by ordinal member names and
values, including nested NULL. COUNT(*) remains the unquantified row count; ALL/DISTINCT with
star and quantifiers on scalars fail CD00011. Invalid arities retain CD00006. A directly built
call with an invalid quantifier, a scalar quantifier or quantified star fails CD01029 in binding.
Single-argument registered aggregates also accept the quantifiers and retain their declared
NULL/MISSING policy. Aggregate calls are valid in grouped or ungrouped SELECT, HAVING and
ORDER BY; the existing prohibition in WHERE, GROUP BY, RETURNING and nested aggregates remains.

| Aggregate | Admitted inputs | Empty or no admitted inputs | Result |
| --- | --- | --- | --- |
| COUNT(expr) | Every non-NULL, non-MISSING value | 0 | Int64 |
| SUM, AVG | Numeric values; NULL/MISSING skipped; valued nonnumbers fail CD02008 | NULL | Decimal |
| MIN, MAX | Every non-NULL, non-MISSING value, ordered as grouping | NULL | Selected value type |
| ARRAY_AGG | Every non-MISSING value, including NULL and complex values | NULL | Owned JSON array |
| BOOL_AND, EVERY(expr) | Booleans only; NULL, MISSING and other kinds skipped | NULL | Boolean conjunction |
| BOOL_OR | Booleans only; NULL, MISSING and other kinds skipped | NULL | Boolean disjunction |
| STDDEV, VARIANCE | Numbers only; NULL, MISSING and other kinds skipped | NULL | Decimal sample statistic |

ARRAY_AGG promises no input ordering. Its DISTINCT variant includes at most one explicit NULL;
all-MISSING input gives NULL. Boolean aggregates are Cohesion extensions and do not coerce SQL++
Truth values: BOOL_AND(1) is NULL. EVERY(expr) is an aggregate call; the existing quantified
predicate EVERY v IN arr SATISFIES cond END retains its own AST and empty-array TRUE rule.
Quantified collections and predicates may contain aggregate calls wherever the enclosing clause
allows aggregates; those calls use the enclosing group. The same holds for ARRAY and FIRST.
The aggregates of a group are computed before the elements are visited, so the argument of an
aggregate cannot use the variable of a quantifier or comprehension around it (CD05001):
ANY v IN [1, 2] SATISFIES SUM(d.n) * v > 5 END is valid, and SUM(d.n * v) in its place is not. A
variable that the argument itself introduces is visible in it. An aggregate inside another aggregate
remains CD05001.
STDDEV and VARIANCE divide by n - 1 for n > 1 and return zero for one numeric input. They use
exact integer moments at decimal scale 28; retained state is bounded by the decimal domain and
Int64 input count. VARIANCE rounds the final rational value to decimal using nearest-even rounding.
STDDEV converts the BCL square root through its shortest round-trip representation, like SQRT,
using the unrounded rational whenever variance is not exactly representable as decimal. A final
out-of-range result retains CD02007, decided from the exact rational. A floating conversion beyond the decimal boundary falls back to nearest-even decimal rounding, including decimal.MaxValue; an intermediate moment cannot overflow or underflow.

The [Couchbase aggregate reference](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/aggregatefun.html)
defines ALL/DISTINCT, ARRAY_AGG's unknown handling and the named sample statistics. The owner
selected these defaults on 2026-10-25. Existing SUM/AVG nonnumber refusal is preserved.

A grouped select computes its aggregates while it reads its rows (#2323). It needs memory for its
groups and for the values that DISTINCT and ARRAY_AGG collect, not for its documents. An aggregate
takes every row of its group, also when HAVING, CASE or a LIMIT leaves its value out. An error in it
is raised only where its value is read, but a memory or work budget that it uses up ends the
statement. What a group costs is described in
[Groups are computed while the rows arrive](../../Assimalign.Cohesion.Database.Documents/docs/DESIGN.md#groups-are-computed-while-the-rows-arrive-2323).

Retained SELECT source rows, catalog identities/sort staging, group keys, the rows of a GROUP AS,
aggregate states, DISTINCT sets, ARRAY_AGG inputs and results, and projection/order storage charge
StatementMemoryBudget (#1753). Exhaustion gives CD05018 before any result is published.
Aggregate-call failures keep the call span; RETURNING keeps its clause span. Sources and groups
release reservations on every exit. DISTINCT sets and array input lists release with their group;
HAVING scratch releases per predicate, projected results are charged separately, and ORDER BY
storage releases after sorting. JSON charges UTF-8/token metadata and ownership; input and result
representations are charged separately while both live. INSERT/UPSERT SELECT sources and RETURNING
share the operation counter. DML pending buffers share this estimate (#1755); it excludes application
callback-owned state. Exhaustion aborts explicit work and preserves reusable sessions after rollback. EXPLAIN lists aggregate names and
quantifiers in Group detail without evaluating arguments or reading documents. Arrays, booleans,
NULL and decimals use existing wire values and headers; no frame or format version changes.
GROUP AS and group-term aliases use the same grouping stage, as described below.

## GROUP AS and group-term aliases (#1729, OQ-G2)

`GROUP BY expr [AS alias], ... GROUP AS g` retains an owned JSON array of binding-wrapper
objects. AS may be omitted for a group-term alias. GROUP AS requires at least one GROUP BY
term; a bare `GROUP AS g` is CD00012. GROUP BY over an empty input produces no groups and no
synthetic wrapper; a projected g still has Json column metadata. Ungrouped aggregates retain
their existing one-empty-group behavior and cannot declare GROUP AS.

Each wrapper has one member for the FROM binding (the explicit alias, otherwise the collection
name, or its final segment as written for a system source), one for each UNNEST binding, and one
for each explicitly named group term. For example,
`FROM items d LEFT UNNEST d.tags t GROUP BY d.kind AS key GROUP AS g` produces
`[{"d": {original document}, "t": element, "key": group value}, ...]`.
The FROM member preserves object, array, scalar and NULL roots. MISSING bindings and MISSING
group aliases omit their members; explicit NULL members remain. LEFT UNNEST's absent element
therefore omits t. Unnamed group terms add no wrapper member. No group-array element ordering
is promised. This follows Couchbase's [GROUP BY / GROUP AS wrapper and alias contract](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/groupby.adoc#L47-L81),
with the owner's requirement to include group-term aliases. LETTING stays unavailable (CK00001),
while correlated subqueries and FROM-array sources execute. LETTING remains contextual as a field or FROM/UNNEST name; use AS or quotes for a group-term alias named letting.

Group terms evaluate against the input row, independently of other group-term aliases.
Named terms then bind each member's computed value for aggregate row inputs and bind the
representative key in SELECT, HAVING and ORDER BY. Group AS g is visible after grouping in
those clauses, including nested constructors, scalar calls, ARRAY/FIRST comprehensions and
ANY/SOME/EVERY predicates. A path such as `g[0].d.name` addresses a wrapper; a comprehension
such as `ARRAY r.d.name FOR r IN g END` maps the members. Local variables shadow group bindings
only within their lexical scope. Existing standalone projection aliases still take precedence
in ORDER BY. WHERE and GROUP BY retain input-field lookup and do not see these new bindings.
Original input fields outside aggregate calls still have to be a key or a part of one; GROUP AS
does not relax that rule. Names are ordinal and case-sensitive; quoted whitespace names retain
their exact identifier value. Empty/duplicate declarations and collisions
with FROM or UNNEST names are CD01030; malformed direct-AST alias lists use that code too.
GROUP AS cannot appear in an aggregate's row input (CD01031), where the array does not yet
exist; a local variable introduced inside that row-input expression may reuse the name.

GROUP AS shows every row of a group, so the statement keeps all matching rows until the group is
read. Wrappers, the final group array, these rows, group keys, aggregates, DML pending buffers and
projected results share StatementMemoryBudget. Alias bindings charge a shared key representation
once while retaining per-row binding overhead; independently owned values and serialized JSON
copies are charged separately. Temporary wrappers release after constructing the array; arrays
remain charged through HAVING, projection and ordering. Rejected groups
release their array charge immediately. Every exit releases staging reservations, including
cancellation and CD05018. Output JSON owns its data independently. EXPLAIN records group_as
and group_aliases on Group (or system-source detail) without reading or evaluating inputs.
Queries without grouping metadata retain their base allocation shape. Existing Json values
and headers carry the arrays over InMemory and TCP; no format/version change is required.

## ARRAY and FIRST comprehensions (#1728)

`ARRAY expr FOR v IN arr [WHEN cond] END` and
`FIRST expr FOR v IN arr [WHEN cond] END` accept one IN binding. They follow
[Couchbase range transformations](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/collectionops.html#range-transformations).
The collection evaluates outside the new variable's scope; mapping and WHEN evaluate inside it.
Nested variables shadow outer variables and fields and restore the enclosing scope at END.
Parenthesized mappings are accepted, including mappings followed by CASE, nested ARRAY/FIRST or
ANY/SOME/EVERY expressions without extra parentheses. Mapping and WHEN may nest these forms.
The expressions compose with all current scalar contexts,
including registered arguments, grouped projections, aggregate arguments, UNNEST and RETURNING.
Closed mappings using only local paths also execute in INSERT/UPSERT VALUES. Calls in VALUES
retain their existing refusal. Collection, mapping and WHEN are all validated even on empty inputs.
They may contain aggregate calls wherever the enclosing clause allows aggregates, under the
[rule for quantifiers](#aggregate-quantifiers-and-native-aggregates-1729-oq-g1):
ARRAY v FOR v IN ARRAY_AGG(d.n) WHEN v < MAX(d.n) END.

Closed comprehensions and quantified predicates preserve ordinary short-circuit evaluation in
WHERE, VALUES and constructors. A failed speculative index-bound evaluation is discarded; its
OQL error occurs only if execution visits that expression. Cancellation still propagates.

ARRAY keeps input order and omits mapped MISSING values; NULL mappings remain array elements.
An empty input or no retained mappings returns []. WHEN keeps only SQL++ Truth true, so NULL
and MISSING conditions exclude the element. FIRST stops at the first qualifying element and
returns its mapping, including MISSING or NULL; it returns MISSING when none qualifies.
Both operators return MISSING for MISSING input and NULL for NULL or non-array input, as ANY does.
Named projections omit MISSING; RAW/VALUE retains the existing conversion of top-level MISSING
to JSON null. These defaults implement the owner decisions of 2026-10-25; FIRST's selected
MISSING does not advance to a later element.

WITHIN, position variables, multiple bindings, OBJECT transformation and the retired ARRAY()/FIRST()
function spellings remain unsupported. Syntax and depth use CD00002/CD00005; CD01027 identifies
an empty binding in a direct AST. Grouped expression matching and metadata validation preserve
lexical binding identity. Execution checks cancellation per element. ARRAY constructs owned JSON
using the existing depth limits; retained RETURNING arrays consume the existing statement budget
(CD05018), and constructor depth retains CD05015. No wire or persisted format changes.

## Quoted identifiers

Double-quoted collection, property and alias names accept doubled `""` as one embedded
double quote: `"a""b"` names `a"b`. This extends the existing double-quoted identifier syntax;
it does not add backtick quoting. A missing closing delimiter is CD00003 (#1235).

`a<-1` and `a <- 1` mean `a < -1`; `<-` is not an OQL arrow (#1647).
`a<--1` is `<` followed by comment `--1`, leaving a missing right operand (CD00002).
`OqlLeftArrowConformanceTests` pins this shared-lexer boundary.

## Storage integrity errors (#1160)

Opening a database in use fails immediately with `CK06008`.
Only process-crash tests retry a sharing or lock conflict, with a 30-second guard (#1713).

A read that detects storage corruption fails with `CK06003`, naming the database and
page and recommending a verified backup. It never succeeds with the damaged data omitted.
The error is an execution failure over the wire; the connection remains usable. A
legitimately reclaimed location retains its existing absence semantics. The engine's
storage-integrity conformance tests cover corrupted media through the executing language.

OQL retains its name and follows the executable SQL++ subset recorded in
[DESIGN.md](DESIGN.md#supported-clause-matrix). It uses the owner-selected Couchbase
MISSING truth table, distinct from NULL. The complete Boolean/predicate tables, null-path
navigation rule, ordering, aggregate behavior, reservations and freed ODMG identifiers
are the [SQL++ dialect contract](DESIGN.md#sql-reservations-and-retired-odmg-words-1126).

`MISSING`, `IS [NOT] MISSING` and `IS [NOT] VALUED` execute. `IS [NOT] NULL` propagates
MISSING; WHERE and HAVING keep only TRUE. Absent fields, incompatible shapes, navigation
through null and out-of-range array indexes produce MISSING. Projected absent members are
omitted from result objects, while explicit null members remain null. Grouping keeps both
states separate; ascending order puts MISSING before NULL and descending reverses that order.
NIL is a NULL synonym; UNDEFINED is reserved and rejected.

Unless LIMIT is zero, LIMIT n, OFFSET m, LIMIT n OFFSET m and OFFSET m LIMIT n execute after
HAVING, DISTINCT and ORDER BY, including system sources and INSERT/UPSERT SELECT. Each operand is an optionally
signed integer literal or a parameter with an integral, non-negative signed Int64 value.
NULL/NIL, MISSING, Boolean, string, fractional, nonfinite and out-of-range counts give CD00007
at the operand; literal 2.0/1e2, LIMIT ALL and arbitrary expressions are also invalid.
Integral decimal/JSON numeric parameters normalize before checking. Missing names retain CD01005.
Missing operands and duplicate clauses give CD00002; LIMIT m, n gives one CK00001 before
validating m, including ALL, negative and string operands. FETCH FIRST gives one CK00001
only when FETCH starts a construct; c.fetch FIRST and c.limit ALL still reject FIRST and ALL.
LIMIT/OFFSET are reserved: quote field names or use d.limit/d.offset; SELECT a AS limit is valid.
UPDATE/DELETE and INSERT/UPSERT VALUES paging stays unsupported, naming the statement and clause
(for example, DELETE LIMIT or INSERT VALUES OFFSET).

The columns of a page have the types of the values on it (#2323). A page that holds only numbers has
a number column, although another page of the same query may hold texts as well. A column without a
value keeps its planned type. LIMIT 0 uses planned column names and types, including Int64 COUNT,
without reading the source. A projection that computes something runs only for the rows that are
returned, so `SELECT 1 / n.a FROM notes AS n ORDER BY n.b LIMIT 10` fails only when one of those ten
rows has a zero. DISTINCT, and VALUE sorted by its own projection, need the projections of every row
that is read.

Scan and seek pages share ordinal document-ID order;
groups use group-key order, system sources catalog order, and ORDER BY ties retain baseline order.
Separate pages need unchanged data or a shared snapshot for repeatability. Completion counts
only returned frames; query AffectedCount remains -1. EXPLAIN includes resolved paging counts.

The [function table](DESIGN.md#supported-clause-matrix) declares META, eleven aggregates and 34
SQL++ scalar functions (#1137). Scalars execute in projections, WHERE, GROUP BY, HAVING, ORDER BY,
UPDATE expressions and INSERT/UPSERT SELECT; VALUES remains constant-only. Unknown calls report
CD00008 and invalid arities report CD00006. The deferred REGEXP functions retain
CK00001. Function tokens stay usable as fields and iteration aliases.

LENGTH counts Unicode scalars. SUBSTR and POSITION use zero-based code-point positions;
POSITION returns -1 for no match. SUBSTR permits a negative start from the end, clamps starts
to the string, and returns NULL for a negative length or fractional index. String predicates
compare ordinally; LOWER/UPPER use invariant case conversion. TRIM defaults to SQL++ whitespace:
space, tab, newline, form feed and carriage return, diverging from SQL's space-only default.
Its optional second argument is a set of code points. Empty REPLACE patterns leave text unchanged.
REPLACE accepts an optional fourth integer argument n and replaces the first n occurrences;
omitting n or using any negative integer replaces all, as
[Couchbase documents](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/stringfun.html#replace).
Zero replaces none; a fractional count gives CD02008.
Constructed string results and work buffers are capped at 1,048,576 UTF-16 units; inputs are
not capped. LENGTH, searching, string predicates and SUBSTR scan without input-sized buffers,
and loops observe cancellation at least every 1,024 iterations.
ROUND uses half-away-from-zero for exact numbers, with negative scales; TRUNC rounds toward zero.
SQRT of a negative number and invalid POWER domains give CD02019; overflow gives CD02007.
Fractional ROUND/TRUNC scales give CD02019. SQRT and nonintegral POWER use BCL double
calculations converted through the double's shortest round-trip representation to the decimal
scalar domain, retaining full double precision; integral POWER uses decimal arithmetic.

Dates use UTC ISO strings `yyyy-MM-ddTHH:mm:ss.fffZ` and Int64 epoch milliseconds. STR_TO_MILLIS
accepts `yyyy-MM-dd` and date plus `T` or space, `HH:mm:ss`, optional 1..7 fractional digits and
optional `Z` or numeric offset. Zone-less inputs mean UTC; invalid inputs and out-of-range epoch
values give NULL. T1 has no format-string argument. NOW_STR/NOW_MILLIS share the transaction-start
instant across every row and statement; autocommit captures one instant for the statement.
COUNT, LENGTH, POSITION and ARRAY_LENGTH return long values and Int64 column metadata, including
empty grouped results. Epoch-millisecond functions also return Int64. Other numeric scalars use Decimal.
Mixed Int64/Decimal projection columns promote to Decimal; numeric cells in heterogeneous columns
also use Decimal so embedded and wire values agree. Uniform Int64 columns retain long values.

`[NOT] IN (a, b)`, `[NOT] BETWEEN a AND b`, `[NOT] LIKE pattern [ESCAPE c]` and searched/simple
CASE execute in projections, filters, grouping and aggregate arguments. IN compares list
items structurally; parentheses always mean a value list, even for one array-valued item.
The array form `x IN d.tags` also executes; a NULL or non-array right operand gives NULL,
and a MISSING operand on either side gives MISSING. `NULL IN []` deliberately retains NULL.
A list that no document changes is read once for the statement and can select an
[index or the named documents](#lists-and-document-ids-2321-2322).
LIKE is ordinal and case-sensitive, `%`
matches any number of Unicode scalars and `_` matches one. Backslash is the default escape;
`ESCAPE ''` disables it. Invalid evaluated escapes and trailing pattern escapes give CD02013.

For IN, a match wins over NULL/MISSING items; without a match NULL wins over MISSING.
A MISSING left operand gives MISSING, and a NULL left operand gives NULL. BETWEEN propagates
MISSING before NULL from any operand or bound, then applies inclusive same-kind scalar
comparisons. LIKE propagates MISSING before treating non-string/NULL inputs as NULL.
Negation preserves both unknown values. CASE skips unknown conditions; an unmatched CASE,
including simple CASE on MISSING, gives ELSE or NULL when ELSE is absent. The engine
[truth tables and Couchbase sources](../../Assimalign.Cohesion.Database.Documents/docs/DESIGN.md#predicate-truth-tables-1127)
record these rules. CASE, WHEN, THEN, ELSE, END and ESCAPE are reserved; `"end"` and `d.end`
remain valid field references.

`FROM items d [INNER | LEFT [OUTER]] UNNEST d.tags [AS] t` executes and can chain bindings.
The alias may be omitted for a path, defaulting to its last named step. INNER drops empty,
MISSING, NULL and non-array operands; LEFT preserves them with t MISSING. Null array elements
stay NULL. Rows follow document ID then array order. WHERE runs after expansion; COUNT(*)
counts expanded rows. With UNNEST, `SELECT *` returns synthetic `{"d":...,"t":...}` objects;
without a FROM alias the source member and path binding are named items. An unaliased system
source uses its last segment as written for synthetic star and GROUP AS wrapper keys.
A plain star without UNNEST preserves stored bytes. ORDER BY projection aliases outrank
UNNEST variables. Variables shadow fields; quantified bindings may shadow enclosing variables.
Duplicate names in one binding list give CD00010. The unaliased collection name is reserved
as a binding: `FROM items LEFT UNNEST tags items` is a duplicate. Inferred duplicate aliases span the final path-name token.
Direct AST duplicates give CD01023. Group-key equivalence preserves lexical binding scope;
a quantified t cannot match an outer t in a grouping expression.

`ANY | SOME | EVERY x IN array SATISFIES predicate END` executes with one scoped variable.
SOME is ANY. Each predicate result undergoes SQL++ Truth conversion; NULL/MISSING results
are not true. ANY is FALSE on empty arrays, EVERY is TRUE. A MISSING collection gives MISSING;
NULL or non-array collections give NULL. `NOT ANY x IN [NULL] SATISFIES x = 1 END` is TRUE,
following [Couchbase ANY](https://github.com/couchbase/query/blob/master/expression/coll_any.go)
and [EVERY](https://github.com/couchbase/query/blob/master/expression/coll_every.go).
UNNEST, INNER, LEFT, OUTER, EVERY and SATISFIES stay contextual names. END remains reserved.
UNNEST/JOIN/NEST in UPDATE/DELETE, FLATTEN calls, multi-binding quantifiers, general JOIN/NEST
predicates, WITHIN and ANY AND EVERY remain deferred with CK00001.
The DML refusal applies at an UNNEST clause, so `DELETE FROM items WHERE ANY x IN tags
SATISFIES unnest END` and UPDATE predicates/values may read a field named unnest. A MERGE INTO
inside a CASE result in SATISFIES receives one CK00001 naming MERGE.

UPSERT INTO collection [AS alias] (KEY, VALUE) VALUES (key, value) [, ...] and
UPSERT INTO collection (KEY outputName [, VALUE outputName]) SELECT ... execute with
INSERT's validation and MISSING rules. Existing identities receive complete replacements;
absent properties disappear and each written identity receives a fresh version. Without VALUE,
the complete projected row becomes the document. Every source row is staged before writes.
A repeated key fails the whole statement with DocumentDuplicateKeyException (CD03012).
OPTIONS remains CK00001 at its token. RETURNING follows the contract above. INSERT and UPSERT both reject
(KEY k, OPTIONS o) SELECT ... with one diagnostic naming OPTIONS, including its expression form. No statement-level version precondition is available;
PutAsync(expectedVersion) and UPDATE WHERE META().version = $v provide optimistic replacement.
EXPLAIN UPSERT returns Upsert or UpsertSelect; without RETURNING, completion reports the affected count without rows.
DocumentUpsertTests, the advertised-clause corpus, wire tests and the recovery fixture cover it.

DELETE FROM collection [AS alias | alias] [WHERE expression] executes through the access that
SELECT chooses for the same predicate: a scan, an index seek or the documents that META().id
names. The complete predicate selects matching ids from the statement snapshot before any
deletion. Omitting
WHERE deletes all content while retaining the collection and index definitions. WHERE 1
matches every document; NULL/MISSING match none. A successful command reports its affected
count through Complete, with Document frames only when RETURNING is present. Conflicts or cancellation roll back the
statement; failure inside an explicit transaction aborts the whole transaction. System
collections remain read-only and Schema-owned collection contents remain mutable.
EXPLAIN DELETE reports Delete plus its access, such as CollectionScan, IndexSeek or KeyLookup,
without writing. USE KEYS,
DELETE LIMIT remains CK00001 at its token. RETURNING follows the contract above. DocumentDeleteTests and the
advertised-clause corpus cover embedded execution; wire and NativeAOT checks cover completion.

UPDATE collection [AS alias | alias] SET path = expression [, ...] [UNSET path [, ...]]
[WHERE expression], or UPDATE with UNSET alone, executes through the same snapshot scan/seek
pipeline. All SET expressions read the original document; all patched documents are validated
before any write. Name segments require objects and SET can create missing intermediate objects.
Every index segment requires an existing array and an in-range index, including UNSET and
SET-to-MISSING beneath missing members; arrays are never created or expanded implicitly.
UNSET of an absent object member is a no-op. SET-to-MISSING removes object members, while
MISSING assigned to an existing array element becomes JSON null. UNSET cannot end in an index,
and root replacement is invalid. Incompatible paths give CD02016; duplicate and prefix-overlapping
SET/UNSET targets after alias normalization give CD01017. Invalid stored JSON or a patched
document deeper than 128 levels gives CD02018. Temporary constructors retain query depth.
Untouched values and property-name spellings retain their bytes; rewritten-container whitespace
may be normalized. A successful UPDATE returns the matched count, including unchanged matches,
and allocates fresh versions. Failure or cancellation writes nothing under the transaction rules
above. EXPLAIN UPDATE describes the access without writing. USE KEYS, LIMIT and FOR remain CK00001. DocumentUpdateTests covers paths, atomicity, serialization and matched counts.

## Set operations (#1803, OQ-S1 and OQ-S2)

`query ::= term ((UNION | INTERSECT | EXCEPT) ALL? term)* ORDER BY? LIMIT? OFFSET?`,
where a term is a SELECT block or a parenthesized query. All three operators have equal,
left-associative precedence, following Couchbase rather than ISO SQL. All three operators execute.
UNION without ALL eliminates duplicates;
UNION ALL preserves every occurrence. Explicit UNION DISTINCT is not SQL++ grammar and
retains one CK00001 spanning both words. UNION, INTERSECT and EXCEPT stay contextual names.
The vocabulary dispositions are:

| Construct | Disposition |
| --- | --- |
| UNION, UNION ALL | Executable, distinct by default |
| INTERSECT [ALL], EXCEPT [ALL] | Executable, distinct by default |
| UNION DISTINCT, INTERSECT DISTINCT, EXCEPT DISTINCT | One CK00001 for the complete construct |

ORDER BY, LIMIT and OFFSET after a compound belong to that compound. An operand can order or
page only inside parentheses; an unparenthesized operand tail followed by another set operator
is CD00002. LIMIT and OFFSET retain the existing signed-Int64 count rules and either clause order.
For example, `(SELECT x AS n FROM [3,1,2] AS x ORDER BY x LIMIT 2) UNION ALL
(SELECT y AS n FROM [5,4] AS y ORDER BY y DESC LIMIT 1) ORDER BY n DESC OFFSET 1 LIMIT 2`
returns named rows with n = 2, then n = 1. An additional outer tail on a lone parenthesized
query that already has its own tail is explicitly deferred with CK00001; its inner tail is never
silently replaced; the refusal spans only the outer tail. A query tree admits exactly 128 operators
along a path, including compounds inside SELECT subqueries. A SELECT leaf contributes the depth
of its deepest nested compound; CD00005 locates the operator that would add level 129.
Query parentheses retain the separate 128-level expression nesting bound.

Rows are values, with no equal-arity requirement. Every set operator reuses DISTINCT/grouping structural
equality: numeric 1 and 1.0 compare equal, object member order does not matter, arrays remain
ordered, named MISSING members are omitted, and RAW/VALUE MISSING becomes NULL before equality.
The first representative survives, in left-input order followed by unseen right-input values.
UNION ALL concatenates in that order. For a value occurring m times on the left and n times on
the right, INTERSECT ALL retains min(m,n) occurrences and EXCEPT ALL retains max(m-n,0).
INTERSECT and EXCEPT without ALL retain the first qualifying left representative, in left order.
EXCEPT ALL consumes right counts against successive left occurrences, retaining the later
unmatched occurrences in left order. Right operands are read before left operands for these two
operators; only equality keys and occurrence counters are retained from the right. Even an empty
left input does not suppress right evaluation, and an empty right input does not suppress left
evaluation, except when the compound LIMIT is zero.
A compound's header shape is chosen statically at planning
(owner decision T3-30), even when the page is empty:

| Operands | Header |
| --- | --- |
| Every leaf is RAW or VALUE | One `value` column |
| Every leaf has the same ordered named projections | Typed columns with those names |
| Differing names, order, arity, mixed RAW/named, or wildcard document shapes | One `document` Json column in whole-document mode |

Named columns widen compatible Int64/Decimal values to Decimal; heterogeneous columns have the
existing Null type descriptor and numeric cells use Decimal. The values on the returned page decide
the type of a column, as in a simple SELECT. A column without a value has the static type that its
operands have in common. Static heterogeneous descriptors propagate through later operators; an
all-null operand alone does not make a column heterogeneous. LIMIT 0 uses the static descriptors
without opening any source, evaluating a callback or running a blocking stage.

Compound ORDER BY expressions address the result members declared by any operand. A member absent
from a particular row evaluates to MISSING; input collection aliases are outside this result scope.
Enclosing aliases do not shadow result members, and absent members stay MISSING even when an
enclosing binding has that name.
Wildcard document operands leave their member names open. Scalar expressions and existing null
placement rules apply; ties preserve concatenation order. CD01038 rejects an unbound result member,
META or star in this result-only scope. CD01037 refuses ORDER BY on an all-RAW/VALUE compound,
which has no named result members. Subqueries within compound ORDER BY retain CK00001.

UNION ALL pulls one operand row at a time without retaining operand results. An operand's own
GROUP BY, DISTINCT or ORDER BY still owns its necessary blocking stages. Distinct keys,
right-side multiset keys/counters, compound sort buffers and retained output share
StatementMemoryBudget (CD05018); row processing,
equality comparisons and sorting consume StatementWorkBudget (CD05020). Each top-level operand
follows standalone SELECT's work rule: only its own subqueries, expression sources or
key joins enable expression charges; plain collection scans remain uncharged beside charged siblings.
Unordered pages stop pulling as soon as the window is complete. EXPLAIN reports
Union/UnionAll, Intersect/IntersectAll or Except/ExceptAll and both
operand trees, header shape, order-key count and resolved paging, without executing sources.

Compounds execute in expression subqueries as arrays, derived FROM, INSERT/UPSERT SELECT and
correlated operands, including forms whose first query term is parenthesized. Their values follow
the static header shape in every position: whole-document cells become array elements or derived
rows directly, with no additional document member. Each operand has its own lexical scope;
explicit outer aliases can supply expression sources while implicit collection names retain
independent collection reads. Nested-query caching requires every operand to be uncorrelated
and cacheable. INSERT/UPSERT bind KEY/VALUE names against the static columns or declared result
members; heterogeneous rows resolve those members per row. An omitted VALUE retains the complete
compound row value. Thus `INSERT … SELECT RAW 'a'` with omitted VALUE stores `{"value":"a"}`,
while adding a compound operand stores the scalar RAW values directly. A missing key/value uses the existing write diagnostic, and all source rows
are staged and validated before any mutation. Subqueries within compound ORDER BY stay CK00001.
A lone parenthesized SELECT is also a valid INSERT/UPSERT source.
Inside IN or NOT IN, a compound whose first operand is parenthesized is a query, subject to the
same RAW/VALUE membership requirement as a directly written query.
Redundant wrappers around a complete query, with no set operator or query tail after its matching
close, retain the signed-off value-list grammar: one item containing the subquery array, with no
CD00014. This includes `x IN ((S UNION T))`, which compares x with the complete array as one item;
over x = 1, 2, 3 and RAW S = 1, T = 3 it returns no rows. In `x IN (((S) UNION T))`, the operator
after the parenthesized first operand selects compound query membership and returns 1 and 3.
A scalar operator or comma following any leading wrapper's matching close also keeps the
expression/list grammar, including through redundant nested wrappers.
Existing single-block subqueries and source bindings inside operands
keep their independent scopes. No disk, catalog or wire format changes are needed.

The syntax and duplicate rules follow [Couchbase set operations](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/union.html).
The pinned grammar is [dql.ebnf:12-32](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/partials/grammar/dql.ebnf#L12-L32);
equal precedence is [n1ql.y:387](https://github.com/couchbase/query/blob/6d40d1dd24e256588af2ff5bf6627ca76135397c/parser/n1ql/n1ql.y#L387).
OqlSetOperationParserTests, DocumentSetOperationTests, OqlExecutionConformanceTests,
DocumentSetOperationWireTests and the NativeAOT guard cover this contract, including a deterministic
1,152-case concatenation/deduplication/multiset oracle over RAW values, whole documents and matching named
projections with typed columns. Canonical keys choose the first representative; Json cells retain
original member order and numeric scale, while generated numeric cells compare by value. A fixed
typed-column trial pins the surviving left and right representatives through Json text and Decimal
scale (3.00 and 4.50). The same generator runs 288 cases over TCP; the wider conformance corpus
checks equality, budgets and both transports.

## Window stage (#1805)

OVER accepts an inline (PARTITION BY ... ORDER BY ...) specification, OVER name, or a
parenthesized copy (name ...). WINDOW name AS (...) declarations follow GROUP BY, GROUP AS
and HAVING and precede final ORDER BY/LIMIT/OFFSET. LETTING remains CK00001. Names preserve
OQL's ordinal, case-sensitive identifier rules. The new window words remain usable as field,
collection, alias and binding names in window-free statements, including inside call arguments.
A function call introduces its OVER suffix, optionally through function modifiers. After an ordinary call, OVER
starts a window before a parenthesized specification or a name token that cannot begin a clause
after an implicit alias. Otherwise the base implicit-alias rules apply. After any of the twelve
window-only names listed below, OVER is always the window keyword. A missing or invalid target
receives CD00002 at that target, asking for a window name or parenthesized specification and
explaining that clause-word names must be quoted. WINDOW followed by
an identifier (including a function name) or quoted identifier, then AS, starts a declaration. RESPECT and IGNORE are modifiers only
as RESPECT NULLS or IGNORE NULLS following a call or its FROM FIRST/LAST modifier. Definitions may copy earlier definitions only;
self/forward references fail CD01042. Duplicate or empty names fail CD01041. A copy cannot
supply PARTITION BY, even when its base has none, or replace an existing ORDER BY (CD01043).
A framed name can be referenced directly by OVER name. Copying it in parentheses or in a
later definition fails CD01053.
A direct AST with neither or both a name and specification also fails CD01043.

All twelve window-only functions require OVER.
They execute after WHERE, grouping and HAVING, before projection, DISTINCT, final ordering and
paging. SELECT projections and SELECT ORDER BY are their only positions at each query level.
Aggregate arguments, SATISFIES and comprehension bodies, WHERE, GROUP BY, HAVING,
DML values/actions and RETURNING refuse with one located CD01044.
A window-only function without OVER also fails CD01044. A window in another window's arguments
or keys, including a named definition's keys, fails CD01045.
An independent subquery, including a MERGE source, owns its own window scope and placements.
A compound's result-only ORDER BY fails CD01044 for window calls; wrap the compound in SELECT.
Grouped expressions and ordinary aggregate results may supply window arguments and keys.
Window keys and arguments do not see projection aliases, including in final ORDER BY.
A window named rows, range, groups, exclude or partition must be quoted in a parenthesized
copy, for example OVER ("rows" ORDER BY x). In that position the unquoted word introduces its clause.
After OVER, names spelled UNNEST, NEST, JOIN, LEFT, INNER, UNION, INTERSECT, EXCEPT, RETURNING,
LETTING or WINDOW must be quoted, for example OVER "union". These words can introduce clauses
after a base implicit alias; reserved clause keywords such as ORDER also require quoting.
Function-name tokens otherwise follow the ordinary name rules.

A built-in scalar function is no window, and its first window word decides the code (#2257).
LOWER(x) OVER () fails CD01052, LOWER(x) IGNORE NULLS OVER () and LOWER(x) RESPECT NULLS OVER ()
fail CD01051, and LOWER(x) FROM FIRST OVER () and LOWER(x) FROM LAST OVER () fail CD01050. A
registered scalar function with OVER fails CD01052 as well. An unknown function
name fails CD00008 on a plain call or a call with a complete OVER clause, even with modifiers.
Without a window, the engine parser reports CD01051 for IGNORE NULLS or RESPECT NULLS on an
unknown call. If FROM FIRST or FROM LAST precedes either modifier, the parser reports CD01050.
Built-in and registered aggregate calls accept OVER.
Window words follow a function call only. After the parenthesized list of a clause, such as
VALUES (...), UNNEST (...), USING (...), INSERT INTO c (...) or OVER (...), they are read as any
other word there, and one that the clause has no place for fails CD00002 at that word (#1857).

Partitions use GROUP BY equality: MISSING and NULL are different partitions, numeric
representations compare by value, strings use ordinal collation, and arrays/objects use the
existing structural order. Window ORDER BY uses the direction/NULLS table below; ASC is the
omitted direction, with NULLS FIRST for ASC and NULLS LAST for DESC. Peers have equal ordering
keys. Without ORDER BY the entire partition is one peer group. Peer order and unordered
ROW_NUMBER/navigation order are unspecified; execution uses stable stage-input order, which
is document identity for a plain collection and source iteration order for expression sources.
A final ORDER BY controls result order independently of the window ordering.

An unaliased window projection uses the lowercase function name, as ordinary calls do.
ROW_NUMBER and ranks are one-based Int64; RANK leaves gaps and DENSE_RANK counts peer groups.
PERCENT_RANK is (rank-1)/(partition rows-1), or Decimal zero for a singleton; CUME_DIST is the
last peer's position divided by partition rows, also Decimal. NTILE returns Int64 bucket numbers:
larger buckets precede smaller ones, with trailing buckets empty when buckets exceed rows.
OQL accepts positive Int64 integer literal bucket counts and nonnegative Int64 integer literal
navigation offsets, optionally unary plus. Zero navigation offsets read the current row.
Parameters, noninteger, NULL/MISSING, negative and row-dependent counts/offsets retain CK00001,
including on empty input. LAG/LEAD default to offset 1, fallback NULL and RESPECT NULLS.
IGNORE NULLS skips both NULL and MISSING when counting toward an offset. Zero reads the current
row. The current row's explicit default is evaluated only when the requested target is absent.
Under RESPECT NULLS, LAG and LEAD evaluate the value expression only at a selected target. A
constant offset visits each target at most once per call, following PostgreSQL
utils/adt/windowfuncs.c:558-574. Under IGNORE NULLS, all five functions evaluate their value
expression once per partition row in window order and reuse the result. This also applies to
volatile expressions. The planner treats calls to application functions, NOW_STR and NOW_MILLIS
as volatile.
OQL preserves JSON value types.

Every partition sees the complete input. LIMIT/OFFSET and index-order shortcuts cannot truncate
it. LIMIT 0 retains eager validation and skips execution. Equal partition and order keys share a sort and
key evaluation using scoped expression equivalence, including implicit aliases. Independent
specifications evaluate keys independently. Window row storage, result bindings, sort indexes,
key payloads, navigation values and output charge StatementMemoryBudget (CD05018); there is
no spill. Work shares StatementWorkBudget (CD05020), including sort comparisons. Reservations
release on success, error and cancellation. EXPLAIN includes WindowAggregate without reading
input values; its detail names partition/order keys and groups that share a sort. Window-only
children have separate iterators; the shared planner and MERGE child iterators retain their base
instance layouts (21 and 28 fields respectively). Exact JOIN-plan and MERGE-parse allocation
guards pin the window-free paths on ARM64 and x64, including an OVER field name.
Using OVER as an identifier does not start the post-parse window walk. Value-function names
also remain usable as collection and header-alias names before a parenthesized key/value list.
Adding OVER selects the nested execution path for the entire statement: scan predicates and
projections also consume StatementWorkBudget and can refuse with CD05020.

A frame follows window ORDER BY, including an inherited ordering. An explicit frame without
ordering fails CD01048. ROW_NUMBER, RANK, DENSE_RANK, PERCENT_RANK, CUME_DIST, NTILE, LAG
and LEAD refuse explicit frames with CD01049.

```text
frame       ::= (ROWS | RANGE | GROUPS) (bound | BETWEEN bound AND bound) [ exclusion ]
exclusion   ::= EXCLUDE (CURRENT ROW | GROUP | TIES | NO OTHERS)
bound       ::= UNBOUNDED PRECEDING | offset PRECEDING | CURRENT ROW
              | offset FOLLOWING | UNBOUNDED FOLLOWING
offset      ::= [ + ] nonnegative-Int64-literal       (ROWS, GROUPS)
              | [ + ] nonnegative-Decimal-literal     (RANGE)
modifiers   ::= [ FROM (FIRST | LAST) ] [ (RESPECT | IGNORE) NULLS ]
```

The short form ends at CURRENT ROW. UNBOUNDED FOLLOWING cannot start a frame, UNBOUNDED
PRECEDING cannot end one, and the start category must precede or equal the end category in the
order shown above (CD01047). Same-direction offsets can yield an empty frame. ROWS counts in
window order, zero means the current row, and the result intersects the partition. Even
9223372036854775807 cannot wrap across it. GROUPS counts distinct ORDER BY peer groups and
includes every row of the selected groups. ROWS retains CK00001 for unsupported offsets.
An invalid GROUPS offset gives CD01056. An invalid RANGE offset gives CD01055. OQL accepts
literal offsets with an optional leading plus. Couchbase also accepts static expressions.
The short form cannot start at FOLLOWING because its end is CURRENT ROW.
[Couchbase frame extents](https://github.com/couchbase/query/blob/6d40d1dd/semantics/semantics_agg.go#L155-L205)

RANGE CURRENT ROW includes every peer. An offset RANGE requires exactly one effective ordering
term (CD01054 for multiple terms). PRECEDING subtracts the offset in ascending order and adds
it in descending order. FOLLOWING reverses those operations. Numeric comparisons include keys
equal to the boundary. OQL compares coefficients on a common decimal scale, including when
the mathematical boundary lies outside Decimal. Ordinary OQL numeric normalization applies
before boundary arithmetic. The offset moves neither a NULL nor a MISSING key. Each uses its
own peer boundary, as in the Couchbase operator. A current Boolean, string, array or object
produces an empty offset frame. With a numeric current key, nonnumeric candidates retain
their ordering position. A frame bounded on both sides by numeric keys excludes them, and an
unbounded side can include them. Explicit NULLS placement applies to the comparison.
[Couchbase ordering restriction and default results](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549/modules/n1ql/pages/n1ql-language-reference/window.adoc#L252-L257),
[ordering-key arithmetic](https://github.com/couchbase/query/blob/6d40d1dd/execution/window.go#L1055-L1082)
and [candidate collation](https://github.com/couchbase/query/blob/6d40d1dd/execution/window.go#L1213-L1236).

EXCLUDE follows an explicit frame (CD01057). All three units use the same peer definition.
CURRENT ROW removes the current physical row. GROUP removes it and all of its peers. TIES
removes the other peers and preserves the current row only if the bounds include it. NO OTHERS
is the default and can be written explicitly. Aggregate and frame value functions use the
remaining members. FIRST_VALUE, LAST_VALUE and NTH_VALUE apply their null treatment to that
sequence. RATIO_TO_REPORT applies exclusion to the denominator and keeps the current numerator.
The eight ranking and navigation calls retain CD01049 for every explicit frame.
[Couchbase exclusions](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549/modules/n1ql/pages/n1ql-language-reference/window.adoc#L312-L338),
[value selection](https://github.com/couchbase/query/blob/6d40d1dd/execution/window.go#L843-L885)
and [ratio evaluation](https://github.com/couchbase/query/blob/6d40d1dd/execution/window.go#L1523-L1543).

With no frame, an unordered aggregate or frame value function sees the whole partition. With
ORDER BY it sees RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW, through the last peer.
RATIO_TO_REPORT is the exception. With no explicit frame it divides by the sum over the entire
partition, even with ORDER BY. Only numeric frame members contribute to the sum. A nonnumeric
current value or a zero or absent sum gives NULL.

Every ordinary aggregate, including a registered aggregate, accepts OVER. ALL and DISTINCT
follow ordinary aggregate semantics, including with ORDER BY or a frame. The result is the
ordinary fold over the members in window order. An empty frame gives COUNT zero and NULL for
all other aggregates. ARRAY_AGG preserves window order, skips MISSING, includes NULL, and
returns NULL for an empty or all-MISSING frame.

FIRST_VALUE and LAST_VALUE return the first or last eligible frame value. NTH_VALUE takes a
positive Int64 literal index and counts eligible members from the first by default. FROM LAST
counts backward. An empty frame or absent index returns NULL.
FROM FIRST/LAST on another window or aggregate function fails CD01050.
These three functions and LAG/LEAD accept RESPECT NULLS (default) and IGNORE
NULLS. IGNORE skips NULL and MISSING. For the three frame value functions, selecting a MISSING
member under RESPECT NULLS yields NULL. OQL extends Couchbase's rule for an all-NULL-or-MISSING
frame to the selected member of each of these functions. See the return values for
[FIRST_VALUE](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549/modules/n1ql/pages/n1ql-language-reference/windowfun.adoc#L383-L385)
and [LAST_VALUE](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549/modules/n1ql/pages/n1ql-language-reference/windowfun.adoc#L624-L626).
LAG and LEAD preserve MISSING when they read a missing target under RESPECT NULLS.
Other window and aggregate functions refuse a nulls modifier with CD01051.

A whole-partition aggregate folds once. A deterministic built-in can extend an unexcluded
prefix in window order. A moving start or exclusion uses these transitions over at most three
ordered intervals.

| Function | Moving state |
| --- | --- |
| COUNT(*) and COUNT(expr) | COUNT(*) keeps an interval count. COUNT(expr) records admission in packed flags and skips NULL and MISSING. |
| BOOL_AND, BOOL_OR, EVERY | Record Boolean admission and truth in packed flags and maintain both counts. |
| SUM, AVG, RATIO_TO_REPORT denominator | Add and remove exact scaled integers when the sum of absolute values at the highest active scale fits a 96-bit Decimal coefficient. Preserve the ordinary fold's result scale. A negative zero input, mixed-scale zero result or possible intermediate rounding or overflow switches the rest of the partition to ordered replay. AVG divides by the admitted count. |
| STDDEV, VARIANCE | Add and remove exact scaled first and second moments, then use the ordinary sample-statistic finalization. |
| MIN, MAX, including DISTINCT | Monotonic queues retain live candidates under the OQL value comparer. The earliest equal value in window order wins. |
| ARRAY_AGG and remaining DISTINCT aggregates | Replay in order to preserve array order, distinct admission and result representation. |
| Arguments containing subqueries | Replay moving frames to preserve when the subquery executes. |
| Registered aggregates and volatile arguments | Replay changing frames in order. A successful nonempty callback fold finishes once. |

Numeric moving aggregates retain one Decimal and an admission flag per partition position.
An extremum releases a candidate's payload when it expires or a better value displaces it.
The executor releases moving state at partition exit. If the state or a row's evaluation
and result do not fit the statement memory budget together, it releases the moving state,
replays that row's frame in window order and finishes the partition by ordered replay.

OQL normalizes finite floating inputs to Decimal before aggregation. Computed Int64 inputs
participate in decimal arithmetic. The existing numeric type and overflow diagnostics apply.
Callbacks and volatile aggregate arguments share a 1,000,000-member replay limit across the
statement (CD05024). Boundary moves, transitions, comparisons and member visits consume
statement work (CD05020). EXPLAIN's WindowAggregate
details give the written or default frame for functions that use one.

Function registration reserves all twelve window names: ROW_NUMBER, RANK, DENSE_RANK,
PERCENT_RANK, CUME_DIST, NTILE, LAG, LEAD, FIRST_VALUE, LAST_VALUE, NTH_VALUE and RATIO_TO_REPORT.
Application functions (scalar or aggregate) with these names are refused at registration.
Registering one throws ArgumentException for the function parameter before engine build.
No implicit frame is evaluated by these ranking/navigation functions. No storage or wire
version changes. The sealed window AST and OqlFunction.WindowKind are public metadata;
MERGE's canonical renderer traverses declarations, keys and arguments within its 128-level bound.

OqlWindowParserTests, DocumentWindowTests and DocumentWindowBudgetTests are the parser,
generated brute-force and lifetime corpus. The seeded 10,000-statement MERGE round trip
includes window-bearing source subqueries. Wire and NativeAOT checks run on InMemory and TCP.
The generated oracle covers both directions, all null placements, ties, NULL/MISSING partitions,
mixed numeric representations, ordinal strings, empty/singleton inputs, oversized NTILE buckets,
and zero/out-of-partition navigation. It derives permitted peer permutations from ROW_NUMBER.

## ORDER BY null placement (#1730)

Each term accepts `expr [ASC | DESC] [NULLS FIRST | LAST]`, including projection aliases,
multiple terms and LIMIT/OFFSET. ASC is the omitted direction. The omitted placement is FIRST
for ASC and LAST for DESC. FIRST/LAST moves the whole MISSING/NULL block; direction controls
its internal order: ASC keeps MISSING before NULL, DESC keeps NULL before MISSING. Thus the
older “MISSING before NULL” wording means the ascending base order, not every direction.
This follows the pinned [Couchbase table](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/orderby.adoc#L64-L99).
Values retain Boolean, number, ordinal string, array and object order (reversed for DESC).
Equal query keys retain ordinal document identity, independent of direction; later ORDER BY
terms precede that tie break. NULLS stays contextual, so existing fields named nulls remain valid.
Malformed NULLS options give located CD00013; an invalid direct-AST placement gives CD01032.
NULLS ALL, NULLS DISTINCT and numeric options report CD00013 at the option; bare NULLS reports
it at end of input. NULLS FIRST LAST reports CK00001 at the extra LAST, outside the completed suffix.
No new sorting bound or budget diagnostic is introduced; retained sorting still uses CD05018.

| Term | First to last |
|---|---|
| ASC / ASC NULLS FIRST | MISSING, NULL, values ascending |
| ASC NULLS LAST | values ascending, MISSING, NULL |
| DESC / DESC NULLS LAST | values descending, NULL, MISSING |
| DESC NULLS FIRST | NULL, MISSING, values descending |

## System collections

`COHESION_SCHEMA` identifies system sources in the current database. Qualified source
names compare case-insensitively. An unaliased source binds the final segment as written.
System sources can be read through ordinary SELECT, including subqueries, the FROM
input of key JOIN or NEST, and UNNEST of a value from the source. A write or DDL that
targets a system source receives CD04004.

The catalog sources are `INDEXES`, `OBJECT_OWNERSHIP`, `COLLECTIONS` and `FIELDS`.
They read the statement snapshot, including the transaction's own changes.
`COHESION_SCHEMA.COLLECTIONS` emits one document per visible collection in ordinal
collection name order.

| Column | Value |
| --- | --- |
| `COLLECTION_CATALOG` | Database name |
| `COLLECTION_NAME` | Collection name |
| `OWNER` | `Adhoc` or `Schema`, as in `OBJECT_OWNERSHIP` |
| `OWNING_SCHEMA` | Owning schema name or JSON null, as in `OBJECT_OWNERSHIP` |
| `INDEX_COUNT` | Number of index definitions visible for the collection |

`COHESION_SCHEMA.FIELDS` emits one document per collection, field path and kind
observed in the sample. The default order is ordinal by collection name, then
path, then kind.

| Column | Value |
| --- | --- |
| `COLLECTION_CATALOG` | Database name |
| `COLLECTION_NAME` | Collection name |
| `FIELD_PATH` | Document-relative path |
| `FIELD_DEPTH` | Path steps, starting at 1 for a top-level property |
| `DATA_TYPE` | `array`, `boolean`, `null`, `number`, `object` or `string` |
| `DOCUMENT_COUNT` | Sampled documents that contain the path and kind at least once |
| `SAMPLED_DOCUMENTS` | Number of documents examined for this collection |
| `IS_SAMPLE_COMPLETE` | True if the sample includes every visible document in the collection |
| `IS_PATH_LIST_COMPLETE` | True if every observed path-and-kind pair within the depth limit was recorded |

Paths preserve the exact case and Unicode characters of field names. An identifier
that OQL accepts in its position is written bare. A segment that needs quoting uses
double quotes with any embedded double quote doubled, as in `"a.b"."has space"` or
`"a""b"`. Keywords require quotes at the root and can appear bare after a dot.
An empty name uses `['']`. For an empty root name, append that spelling to a
source alias as in `SELECT d[''] FROM items d`. Qualifying a path with a distinct
source alias also resolves collisions between field names and query bindings.

An array contributes its own path and kind. Its elements share an extra path step
written `[*]`, as in `tags[*]`, `contacts[*].name` or `matrix[*][*]`. This marker
describes all elements. OQL field access uses a concrete index such as `tags[0]`
or expands the array with UNNEST. A root array begins with `[*]`. Empty containers
contribute their container kind and scalar roots have no field paths.
Missing properties contribute no row. Integral and fractional JSON values both
use `number`.

The sample covers the first `SampleDocumentLimit` (1,000) visible documents in
ordinal document ID order per collection. This gives each collection a fixed
document read ceiling. At `SampleDepthLimit` (16), a container contributes only
its own kind. `SampleRowLimit` (4,096) bounds distinct path-and-kind pairs in
each collection. Pairs are admitted in document scan and JSON encounter order.
When a new pair would exceed the cap, already admitted pairs keep counting and
`IS_PATH_LIST_COMPLETE` becomes false. Sampling uses the existing statement
memory and work budgets, with CD05018 and CD05020 on exhaustion.

A top-level WHERE conjunct comparing the source field `COLLECTION_NAME` by
equality to a literal or parameter restricts sampling to the matching name.
`COLLECTION_NAME IN (...)` with string literals can select several collections.
Name values compare ordinally and case-sensitively. Top-level conjunctions
intersect their eligible collection names. The full predicate still runs on the
rows. OR, NOT and join conditions supply no collection filter. EXPLAIN displays
`SystemCollection` with a `collection_filter` detail when a filter is pushed.

## Index DDL (#1135)

CREATE [UNIQUE] INDEX [IF NOT EXISTS] name ON collection (path [, path ...]) and
DROP INDEX [IF EXISTS] name ON collection execute. Indexes have 1..32 distinct ordered paths;
root bracket-string names such as ['x.y'], nested members and integer array subscripts work.
UNIQUE is a Cohesion extension in SQL spelling and remains reserved elsewhere (SELECT UNIQUE(a)
is CK00001). Conditional creation skips an existing name regardless of its definition.
An absent conditional DROP is a no-op; existing schema ownership still refuses.
Unconditional duplicate creation fails with CD03024; an absent unconditional DROP fails with
CD01025. An encoded composite key beyond 1024 bytes fails with CD02026. An encoded index
definition beyond the 8,092-byte catalog record limit fails with CD03026 before any posting
extraction or physical tree creation, including definitions with large path lists. These errors
carry structured diagnostics. OQL index DDL is autocommit-only; an explicit transaction refuses
it with CD04105 before catalog access. After a failed autocommit statement the next can run immediately.
PATHS in COHESION_SCHEMA.INDEXES is the ordered array, PATH is its first entry, and IS_UNIQUE is real.

### Geospatial indexes and queries

```sql
CREATE INDEX [IF NOT EXISTS] name ON collection (path) USING GEO
DROP INDEX [IF EXISTS] name ON collection

CREATE INDEX places ON shops (address.location) USING GEO
SELECT META(s).id AS id, GEO_DISTANCE(s.address.location, @here) AS metres
FROM shops s
WHERE s.open = TRUE AND GEO_WITHIN_DISTANCE(s.address.location, @here, 5000)
ORDER BY GEO_DISTANCE(s.address.location, @here) ASC NULLS LAST LIMIT 10 OFFSET 5

SELECT META().id FROM shops
WHERE GEO_INTERSECTS(address.location, {type:'Point', coordinates:[179.5,10]})
```

`GEO` is contextual. The four function names remain identifiers outside calls.
Use one path, with no UNIQUE, INCLUDE MISSING, array projection, second key,
WITH options or trailing WHERE (CD03029). Normal conditional DDL, autocommit,
ownership and DROP rules apply. `COHESION_SCHEMA.INDEXES` reports
`INDEX_KIND = 'GEO'` with NULL MIN, MAX and BITS.

#### Values and topology

Use one GeoJSON geometry object at the path and an OQL object literal or JSON
object parameter for the query. A query object accepts single- or double-quoted
strings. Repeated names in a query literal reach the reader in source order.
The shared GeoJSON reader and spherical validity check govern both operands.
The case-sensitive `type` is Point, LineString, Polygon, MultiPoint, MultiLineString,
MultiPolygon or GeometryCollection. Supply `coordinates`, or `geometries` for a
collection. A position is exactly two finite numbers in WGS84 degrees, longitude
in [−180,180] followed by latitude in [−90,90]. A third ordinate is refused.

The reader rejects `features`, `geometry`, `properties`, `crs`, duplicate recognized
members, the wrong payload and malformed arrays. An optional `bbox` must contain
four finite numbers. It skips foreign members as RFC 7946 §6.1 permits.
For Polygon and MultiPolygon, `cohesion:reversedRings` lists strictly increasing
zero-based ring numbers to reverse when restoring their original order.

Edges follow minor great-circle arcs across the antimeridian and over poles.
An antipodal pair cannot define an edge. A polygon has a closed simple shell
followed by holes. Either winding selects each ring's smaller side. An exact
hemisphere is ambiguous and invalid, and reversing a ring cannot write a polygon
larger than a hemisphere. See the [spherical validity rules](../../Assimalign.Cohesion.Database.Types.Spatial/docs/DESIGN.md#edges-boundaries-and-validity).

Missing, NULL, malformed and invalid stored values contribute no key and all four
functions return NULL. This includes Feature and FeatureCollection, out-of-range
positions, refused members and invalid rings. A valid empty geometry such as
`{type:'Point',coordinates:[]}` also contributes no key. With either operand
empty, distance is NULL and all three relations are false for valid operands.
An invalid query geometry or negative or nonfinite metre threshold raises
CD02034 during binding, even over an empty collection.

| Expression | Exact result |
|---|---|
| `GEO_DISTANCE(path, geojson)` | Minimum great-circle distance as a decimal in metres, on a sphere of radius 6,378,100 metres. |
| `GEO_WITHIN(path, geojson)` | The query geometry covers every point of the stored geometry, including its boundary. |
| `GEO_INTERSECTS(path, geojson)` | Shared spherical intersection, including contact and gaps of at most ten micrometres on the shared PostGIS sphere. |
| `GEO_WITHIN_DISTANCE(path, geojson, metres)` | The minimum distance on the same sphere as GEO_DISTANCE is at most the finite nonnegative threshold, including equality. No intersection tolerance is added. |

#### Access and paging

The functions give the same exact results without an index. A required WHERE
term (alone or under AND) using one of the three predicates with literal or
parameter arguments on the indexed path can drive `GeoRangeScan`. It scans the
query covering, buffered by the metre threshold for GEO_WITHIN_DISTANCE,
removes duplicate documents and checks the original predicate.

`GeoNearest` requires a single ascending GEO_DISTANCE key, a nonempty Point
origin and LIMIT with **LIMIT + OFFSET ≤ 4,096**. Stored shapes may be of any
supported kind. The full WHERE runs before ranking. Ties use ascending ordinal
document ID. NULL distances sort first by default. Use NULLS LAST or a distance
IS NOT NULL predicate to keep them off a full page. When NULLs can contribute,
the executor checks the same catalog snapshot for unindexed values. EXPLAIN gives
the reason for `ExactGeo`, including non-point origins, descending or additional
sort keys, a missing index or LIMIT, a larger window, and a WHERE for which another
index or the ids name a few documents (`few_documents`). Both accesses serve a select
anywhere in a statement, such as a subquery, where the path belongs to the collection of that
select. They only save time: a statement without the memory for the search reads the documents
without the index.

#### Differences from MongoDB 2dsphere

- MongoDB declares a `2dsphere` key, including compound and partial definitions. Cohesion uses one path with USING GEO and no options or partial filter.
- MongoDB also indexes legacy coordinate pairs and arrays of locations. Cohesion requires one geometry object, with multipart values expressed as GeoJSON.
- MongoDB can ignore ordinates after longitude and latitude in a GeoJSON point. Cohesion rejects a third ordinate.
- MongoDB rejects malformed indexed geometries on write. Cohesion accepts the document, omits its key and returns NULL for that value.
- MongoDB skips empty field arrays but rejects an indexed GeoJSON Point with empty coordinates. Cohesion accepts a valid empty geometry and returns NULL distance and false relations.
- MongoDB can use a custom strict-winding CRS for a large single-ring polygon in `$geoWithin` and `$geoIntersects`. Cohesion refuses `crs` and always takes the smaller side.
- MongoDB's `$geoWithin` uses an enclosing region and does not guarantee inclusion along shared boundaries. Cohesion uses boundary-inclusive coverage for any supported query geometry.
- MongoDB's `$geoIntersects` does not guarantee edge-only or vertex-only matches. Cohesion includes those contacts and uses the shared ten-micrometre tolerance.
- MongoDB's GeoJSON `$near` and `$nearSphere` require an index and a point and return matching locations in proximity order. Cohesion can sort any shapes without an index, orders equal distances by ID and retains NULL distances.
- MongoDB expresses near-distance bounds through operator options, with radians for legacy spherical pairs. Cohesion exposes decimal metres and an inclusive metre predicate for any query geometry.

#### Differences from Azure Cosmos DB for NoSQL

- Cosmos DB configures spatial paths and types through an indexing policy. Cohesion declares a named index in OQL and accepts all seven geometry kinds on its path.
- Cosmos DB uses polygon winding to distinguish the intended geography from its complement. Cohesion takes the smaller side in either winding.
- Cosmos DB can skip invalid spatial data and yield undefined. Cohesion returns NULL for invalid stored values and raises CD02034 for invalid query operands.
- Cosmos DB offers geography and planar geometry modes for `ST_DISTANCE`. Cohesion's GEO_DISTANCE always uses the specified sphere in metres and GEO_WITHIN_DISTANCE compares metres inclusively.
- Cosmos DB's `ST_WITHIN` requires interior overlap. Cohesion includes a point lying solely on an edge or vertex.
- Cosmos DB's `ST_INTERSECTS` tests spatial intersection. Cohesion also accepts gaps within the shared spherical tolerance.

### Planar indexes and queries

```sql
CREATE INDEX [IF NOT EXISTS] name ON collection (path)
    USING PLANAR [WITH {"min": n, "max": n, "bits": n}]
DROP INDEX [IF EXISTS] name ON collection

CREATE INDEX places ON shops (address.xy) USING PLANAR
    WITH {"min": -500, "max": 500, "bits": 20}

SELECT META(s).id AS id, PLANAR_DISTANCE(s.address.xy, @origin) AS distance
FROM shops s
WHERE PLANAR_WITHIN_BOX(s.address.xy, [-20,-10], [20,10]) AND s.open = TRUE
ORDER BY PLANAR_DISTANCE(s.address.xy, @origin) ASC NULLS LAST LIMIT 10 OFFSET 5
```

Documents without a valid point have a NULL distance. Like other NULLs, these
sort first in ascending order. `NULLS LAST` keeps them off the page when enough
valid points fill it. To exclude them from every page, use
`WHERE PLANAR_DISTANCE(s.address.xy, @origin) IS NOT NULL`.

The key is a single document path. `PLANAR` is contextual. The four function names
remain identifiers outside calls. UNIQUE, INCLUDE MISSING, array projections, a
second key and a trailing WHERE conflict with this method (CD03029).
Conditional DDL, autocommit, collection ownership and ordinary DROP rules apply.

| Option | Default | Accepted values |
|---|---|---|
| `min` | −180 | Finite inclusive lower bound on both axes |
| `max` | 180 | Finite exclusive upper bound on both axes, strictly greater than min |
| `bits` | 26 | Integer from 1 through 30, one grid level per bit per axis |

Supply any subset once, in any order. Invalid, repeated and unknown options
raise CD02029. `COHESION_SCHEMA.INDEXES` reports `INDEX_KIND = 'PLANAR'`,
`MIN`, `MAX` and `BITS`. The three settings are NULL for other kinds.

A point is a JSON array of exactly two finite numbers `[x,y]`. The index maps
each axis onto the closed grid [min, max] and checks **min ≤ coordinate < max**
before assignment. The lower bound and the largest representable number below
max belong to the grid. A number below min or at or above max on either axis
raises CD02032. A refused INSERT, UPDATE, UPSERT or put leaves no change.
CREATE checks the existing documents before building the tree. Missing, NULL
and malformed values have no spatial key. All four functions return NULL for
them. Query shapes can extend beyond the index extent.

| Expression | Exact result |
|---|---|
| `PLANAR_WITHIN_BOX(path, [x1,y1], [x2,y2])` | Inside the axis-aligned box between opposite corners, including all edges and corners. A collapsed dimension gives a segment or point. |
| `PLANAR_WITHIN_CIRCLE(path, [x,y], radius)` | At most the nonnegative finite radius from the center, including the circumference. Radius zero matches the center. |
| `PLANAR_WITHIN_POLYGON(path, [[x,y], ...])` | Inside one simple polygon, including edges and vertices. Supply at least three vertices in either winding. Closing the ring explicitly is optional. |
| `PLANAR_DISTANCE(path, [x,y])` | Euclidean distance in coordinate units, returned as an OQL decimal. |

Both the planar family and GEO_WITHIN include points on polygon edges and vertices.

Malformed shape arguments raise CD02033, including self-intersecting polygons.
Literal and parameter shapes are checked even for an empty collection. The closed
ring may contain up to 65,536 positions. Use JSON array parameters for points and
rings and a number for the radius.

A mandatory WHERE predicate (alone or under AND) over a matching path with
literal or parameter arguments can drive `PlanarRangeScan`. Every candidate
passes through the original exact predicate. A single ascending distance key
with LIMIT and **LIMIT + OFFSET ≤ 4,096** can drive `PlanarNearest`. The search
checks the entire WHERE before ranking, including another shape on the same path.
Equal distances use ascending ordinal document ID. NULL distances come first by
default and last with NULLS LAST, including when a page cuts through a tie.
The same exact functions apply with or without an index. EXPLAIN reports
`ExactPlanar` with the reason when a spatial access cannot be used, including
a larger window, descending order, an origin outside the closed grid or a WHERE for
which another index or the ids name a few documents (`few_documents`). Both accesses
serve a select anywhere in a statement, such as a subquery, where the path belongs to the
collection of that select. They only save time: a statement without the memory for the
search reads the documents without the index.

#### Differences from MongoDB 2d

- **Syntax.** MongoDB uses a `2d` key and `$box`, `$center`, `$polygon` and `$near`. Cohesion uses USING PLANAR and the four OQL functions above.
- **Embedded objects.** MongoDB accepts the first two fields of an embedded object as coordinates. Cohesion accepts only the two-number array.
- **Malformed locations.** MongoDB rejects malformed locations in a 2d-indexed field. Cohesion skips them and returns NULL for the location.
- **Multiple locations.** MongoDB can index several coordinate pairs in one field. Cohesion indexes one pair at the path.
- **Index definition.** MongoDB supports a compound 2d index with a secondary field and partial index filters. Cohesion accepts one path and no partial WHERE.
- **Resolution.** MongoDB accepts up to 32 bits per axis. Cohesion supports up to 30, the shared grid's maximum level.
- **Nearest rows.** MongoDB requires a geospatial index for `$near` and returns locations. Cohesion can sort without an index and includes rows with NULL distance according to OQL null placement.
- **Spherical operators.** MongoDB permits `$nearSphere` and `$centerSphere` with legacy coordinates. Cohesion's planar functions use Cartesian coordinates only.

### Vector indexes and nearest neighbors

```sql
CREATE VECTOR INDEX [IF NOT EXISTS] name ON collection (path VECTOR)
    WITH {"dimension": n, "similarity": "metric"}
DROP VECTOR INDEX [IF EXISTS] name ON collection

CREATE VECTOR INDEX articles_vector ON articles (embedding VECTOR)
    WITH {"dimension": 3, "similarity": "COSINE"}

SELECT META(a).id AS id, VECTOR_DISTANCE(a.embedding, @q, "COSINE") AS distance
FROM articles a WHERE a.visible = TRUE
ORDER BY APPROX_VECTOR_DISTANCE(a.embedding, @q, "COSINE") ASC LIMIT 10 OFFSET 5
```

The key is one document path. `dimension` is a required integer from 1 through 2,000.
`similarity` defaults to `L2_SQUARED`, as specified by the WITH clause that
[createvectorindex.adoc:166](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/createvectorindex.adoc#L166) includes from [createindex.adoc:487-509](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/createindex.adoc#L487-L509).
`VECTOR` is contextual. The four function names remain available as identifiers outside calls.
`DROP VECTOR INDEX` and `DROP INDEX` are synonyms for every kind of index
([dropvectorindex.adoc:20-22](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/dropvectorindex.adoc#L20-L22)). The ordinary conditional DDL, ownership and
autocommit rules apply. `COHESION_SCHEMA.INDEXES` reports `INDEX_KIND = 'VECTOR'`, the
`DIMENSION` and canonical `SIMILARITY`, a NULL `ANALYZER` and two false flags.
The two vector columns are NULL for other kinds.

`VECTOR_DISTANCE(vec, queryvec, metric)` and its alias `KNN_DISTANCE` compare exactly.
`APPROX_VECTOR_DISTANCE(vec, queryvec, metric)` and its alias `ANN_DISTANCE` can select
approximate neighbors. Every projected distance is computed from the document and
query coordinates, including after an approximate scan. See [vectorfun.adoc:18-45](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/vectorfun.adoc#L18-L45),
[vectorfun.adoc:539-572](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/vectorfun.adoc#L539-L572) and [vectorfun.adoc:665-668](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/vectorfun.adoc#L665-L668).

| Metric (case-insensitive) | Distance, smaller first |
| --- | --- |
| `COSINE` | One minus cosine similarity |
| `DOT` | Negative inner product |
| `L2`, `EUCLIDEAN` | Euclidean distance |
| `L2_SQUARED`, `EUCLIDEAN_SQUARED` | Square of the Euclidean distance, using L2 graph order |

The spellings follow [distance-metric-list.adoc:4-7](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/vector-index/partials/distance-metric-list.adoc#L4-L7) and the metrics in
[vectors-and-indexes-overview.adoc:109-215](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/vector-index/pages/vectors-and-indexes-overview.adoc#L109-L215).
Use nonempty JSON arrays of numbers of equal length. Each OQL decimal converts to
binary32 by the .NET decimal-to-Single conversion (nearest, ties to even at the final
binary32 rounding). A coordinate outside the accepted decimal domain in a query
array or nonfinite after narrowing invalidates the vector. Ordinary document writes
still validate all JSON numbers against the OQL decimal domain. Scalar comparison
supports up to 16,000 coordinates. A zero norm makes cosine undefined.
For either function MISSING, NULL, an invalid operand or unequal dimensions give NULL,
including a string stored on a document path. A string literal or parameter supplied
as a vector is refused with CD02008. An unknown metric gives CD02029.

The first ordering key must be an ascending approximate call on the collection
alias and indexed path, with a literal array or JSON array parameter and a literal
metric matching the index. Dimensions must agree. `EXPLAIN` reports `HnswScan` with
the index, page demand and breadth, or `ExactVectorDistance` with the reason for
ordinary evaluation, including DESC, an earlier sort key, no LIMIT, a different
metric or dimension, no matching index, or a WHERE for which another index names a few
documents (`few_documents`). The select may stand anywhere in a statement, such as a
derived table or a subquery. Exact functions always compare exactly.
The scan requests LIMIT plus OFFSET, at most 4,096 total. A larger page uses exact
evaluation. Search breadth (`ef_search`) is the greater of that demand and 200
without WHERE or 4,096 with WHERE. The scan checks the predicate on each visible
candidate and continues until enough qualify. It can make 20,000 visits, including
upper levels, invisible versions and repair revisits. If exploration ends short, or has
read as many documents as the statement reads without the index, the page is computed
exactly at the same snapshot. The same follows where the statement has no memory for the
exploration.

A companion tree records documents without a usable vector for this index.
These rows participate in filtering, ordinary NULL ordering (first for ascending
order unless NULLS LAST), tie breaking and OFFSET. Use a secondary key to order ties.
Only the choice among valid vectors can be approximate.

#### Differences from Couchbase SQL++

- Couchbase accepts qualified keyspaces, backtick names and conditional clauses on either side of the name; Cohesion uses OQL identifiers, a collection, prefix conditions and the `name ON collection` form ([ddl.ebnf:100-105](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/partials/grammar/ddl.ebnf#L100-L105), [ddl.ebnf:209-221](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/partials/grammar/ddl.ebnf#L209-L221)).
- Couchbase supports Composite Vector indexes in CREATE INDEX; Cohesion requires CREATE VECTOR INDEX and rejects composite and UNIQUE forms with CD03029 ([ddl.ebnf:94-126](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/partials/grammar/ddl.ebnf#L94-L126)).
- Couchbase supports ALL ARRAY and vector decoding expressions; Cohesion requires a single document path with VECTOR ([createvectorindex.adoc:116-127](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/createvectorindex.adoc#L116-L127)).
- Couchbase supports INCLUDE, PARTITION BY, partial WHERE and USING; Cohesion refuses these clauses with CD03029 ([createvectorindex.adoc:68-79](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/createvectorindex.adoc#L68-L79)).
- Couchbase can filter using included scalars before distance evaluation; Cohesion evaluates WHERE on snapshot-visible documents during incremental exploration ([hyperscale-filter.adoc:14-24](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/vector-index/pages/hyperscale-filter.adoc#L14-L24), [hyperscale-idx-examples.sqlpp:51-54](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/vector-index/examples/hyperscale-idx-examples.sqlpp#L51-L54)).
- Couchbase uses IVF and can quantize vectors; Cohesion uses HNSW over full float32 coordinates with a 2,000-dimension index limit ([vectors-and-indexes-overview.adoc:237-261](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/vector-index/pages/vectors-and-indexes-overview.adoc#L237-L261), [index-algorithm-settings.adoc:2-15](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/vector-index/partials/index-algorithm-settings.adoc#L2-L15)).
- Couchbase accepts algorithm, storage and deployment options; Cohesion refuses every WITH key except `dimension` and `similarity` with CD02029, including `description`, `scan_nprobes`, `train_list` and `persist_full_vector` ([createindex.adoc:511-555](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/createindex.adoc#L511-L555), [hyperscale-idx-examples.sqlpp:2-4](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/vector-index/examples/hyperscale-idx-examples.sqlpp#L2-L4), [hyperscale-idx-examples.sqlpp:70-74](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/vector-index/examples/hyperscale-idx-examples.sqlpp#L70-L74)).
- Couchbase accepts base64 vectors; Cohesion accepts only numeric arrays and applies the NULL and explicit-string rules above ([vectorfun.adoc:42-45](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/vectorfun.adoc#L42-L45)).
- Couchbase accepts `nprobes`, `rerank` and `topNScan`; Cohesion requires exactly three arguments and reports CD00006 for additional ones ([vectorfun.adoc:56-75](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/vectorfun.adoc#L56-L75)).
- Couchbase describes index selection by field, metric and dimension; Cohesion additionally requires a bounded leading ascending order in a simple collection query, uses exact fallback and returns exact projected distances ([vectorfun.adoc:24-38](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/vectorfun.adoc#L24-L38)).
- Couchbase provides `ISVECTOR`, `NORMALIZE_VECTOR`, `ENCODE_VECTOR`, `DECODE_VECTOR` and aliases; Cohesion leaves them unknown (CD00008, [vectorfun.adoc:291-293](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/vectorfun.adoc#L291-L293), [vectorfun.adoc:349-351](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/vectorfun.adoc#L349-L351), [vectorfun.adoc:398](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/vectorfun.adoc#L398), [vectorfun.adoc:478-480](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/vectorfun.adoc#L478-L480)).

### Full-text indexes and search

```sql
CREATE INDEX [IF NOT EXISTS] name ON collection (path [, path ...])
    USING FTS [WITH { "analyzer": "<name>" }]

CREATE INDEX articles_text ON articles (title, body, tags)
    USING FTS WITH { "analyzer": "english" }

SELECT META(a).id AS id, SEARCH_SCORE(a) AS score
FROM articles a
WHERE SEARCH(a, 'title:"red apple" +fruit -pear OR tags:citr*', {"index":"articles_text"})
ORDER BY SEARCH_SCORE() DESC LIMIT 10

SELECT a.title FROM articles a WHERE SEARCH(a.title, @q)
DROP INDEX articles_text ON articles
```

`USING` and `FTS` are contextual. Both remain available as collection, field and alias names.
Use 1 to 32 distinct document-relative paths, with the same member and array subscripts as
ordinary index paths. A string contributes its analyzed terms. An array contributes each
direct string element in order. Objects, nested arrays, numbers, booleans, NULL and MISSING
contribute nothing. Independent strings leave one unused position between them. An ordinary
adjacent phrase cannot bridge that gap. Each indexed path has its own term namespace.

The case-sensitive analyzer names are `simple` (default) and `english`. Both use the core's
Unicode word analysis with accents preserved. English removes stop words and stems terms.
The analyzer processes both indexed values and query terms, including prefixes.
`COHESION_SCHEMA.INDEXES` reports `INDEX_KIND` (`FTS`, `BTREE`, `VECTOR`, `PLANAR` or `GEO`) and `ANALYZER` (the analyzer
name or NULL for other kinds). `PATH` is still the first rendered path, `PATHS` the ordered array.
Both flags are false for FTS. Normal ownership, conditional DDL, DROP and autocommit rules apply.

`SEARCH(alias[.path], query [, {"index":"name"}])` is a boolean predicate in SELECT, UPDATE
and DELETE filters. The first argument names a collection source in this block, using its
alias when supplied. The second is a string literal or a string parameter. Each option
object has exactly the one quoted key shown and a quoted string value. The JSON-style
double quotes are local to these objects. OQL single-quoted strings work there too.

A field qualifier overrides the receiver path for that clause. A bare alias searches all
indexed paths. Unqualified clauses can match different paths, while every phrase stays on
one path. Among snapshot-visible full-text indexes covering all the effective restrictions,
the first in ordinal index-name order wins. The `index` option restricts this choice to
that name. A failed lookup is an error even under OR or NOT. EXPLAIN shows `FullTextSearch`
and the selected index. Under AND the statement reads the documents that the search finds, less
those that an index or the ids of another condition leave out, and evaluates the remaining filter on
them. Below OR and NOT the search is a test on the documents that the other conditions name, or on
the collection, including documents with no postings.

#### Query string

```text
query       = branch { space "OR" space branch }
branch      = clause { space clause }
clause      = [ "+" | "-" ] [ path ":" ] ( word [ "*" ] | phrase )
phrase      = '"' nonempty-text-without-double-quotes '"'
space       = one or more whitespace characters
```

Outer whitespace is ignored. Standalone uppercase `OR` separates alternatives. Adjacent
positive clauses are all required, so `+` makes the default explicit. A leading `-` excludes
matches in its own alternative. Every branch needs a positive clause. Analyzed empty clauses
drop out, and a branch with no remaining positive terms produces no matches. Phrase positions
include gaps left by stop words. A bare word producing several terms requires all of them in
one path. A prefix must produce a single operand. A field qualifier is a document path in
catalog spelling. Bracket-quoted members can contain spaces or query delimiters. Inside an
OQL string double each apostrophe, as in `SEARCH(d, '[''part-name'']:red')`.

A word is nonempty and ends at whitespace. The characters `" + - : = & ^ | > < ! ? ( ) { } [ ] \ / ~` are reserved within words. A single `*` is allowed only at the end of a word.
There is no query-string escape syntax. Apply OQL's own string escaping first.

`SEARCH_SCORE([alias])` is numeric in SELECT projections and ORDER BY. Omit the alias only
for exactly one SEARCH in the block. For several predicates on the same alias the explicit
form returns the highest matching score. It returns NULL for a row admitted only through
another alternative. Each subquery has its own bindings. Ranking uses the shared frequency
and proximity calculation with default weights and no normalization. Scores depend on
positions in the matching document. For a single search ordered solely by descending
score, the ranked access path breaks ties by ascending unsigned posting reference. Add
a second sort key such as META().id to choose a portable tie order. See [Documents design](../../Assimalign.Cohesion.Database.Documents/docs/DESIGN.md#full-text-indexes)
for the formula and the bounded top-k case.

#### Limits and diagnostics

| Condition | Diagnostic or behavior |
| --- | --- |
| Invalid, empty or duplicate path, or more than 32 paths | CD00002 for invalid syntax or duplicates, CD00009 at path 33, CD03022 for an out-of-range constructed tree |
| UNIQUE, DISTINCT ARRAY, INCLUDE MISSING or a trailing WHERE with USING FTS | CD03029 |
| Unknown analyzer, including different case | CD03030 |
| Encoded definition over 8,092 bytes | CD03026 before allocating index pages |
| Wrong function arity or an aggregate quantifier on a search function | CD00006 for arity, CD00011 for ALL or DISTINCT |
| Unbound query parameter | CD01005 |
| Row-dependent or non-string query, malformed option, extra option or wrong value type | CD02029 |
| Missing, misnamed or non-covering full-text index | CD01058 |
| Invalid source alias or use of SEARCH outside a supported filter | CD01059 |
| Missing, ambiguous or out-of-scope score binding, or invalid score context | CD01060 |
| Bad query syntax | CD02030 with a one-based character position in the decoded string and a source location in the literal or at the parameter |
| More than 128 populated terms or 1,024 dictionary visits per prefix expansion | CD02030 |
| Query operand over 2,046 UTF-8 bytes, operand start offset at least 1,048,575 bytes including prior terminators, nesting over 4,096 or phrase distance over 16,384 | CD02030 |
| Indexed term beyond 1,024 UTF-8 bytes including the one-byte field tag for multiple paths | CD02026. One path permits 1,024 bytes, several permit 1,023. The analyzer skips raw words of 2,047 bytes or more |
| Analyzed vector over 1,048,575 bytes per document per index | CD02031. The payload counts tagged UTF-8 terms, alignment to an even boundary, a two-byte count and two bytes per position. It constrains distinct terms before the posting limit of 355,626 |
| Position and occurrence limits | Positions saturate at 16,383. Analysis retains up to 255 positions per term per string and the merged vector up to 256 per tagged term |
| Build, query, hit set or ranking workspace exceeds the statement grant, or a scan reaches its visit bound | CD05018 with no partial results |

The bulk build reserves 192 KiB for core workspace in addition to the name snapshot,
sorted inputs and one document extraction. It does not spill. Search charges query and
result storage plus scan and ranking workspace. The core scan visit bound is 2,147,483,647.
An analyzed query operand longer than the dictionary key limit cannot match any entry.

The [Couchbase SQL++ functions](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/searchfun.html)
also support Search request objects, additional options and a score metadata identifier.
OQL uses a local transactional index, an explicit source alias and an optional index name.
Paths can include fixed array subscripts. The predicate belongs in a source filter, with
no JOIN ON form. OQL has no remote Search service, fallback index creation, metadata output,
mapping selector or service-specific scoring. The [Couchbase query-string reference](https://docs.couchbase.com/server/current/search/search-request-params.html)
uses optional unsigned terms. OQL requires them within each branch and defines uppercase OR
and a trailing prefix star explicitly. Boosts, comparisons, regular expressions, fuzziness,
ranges and general wildcard patterns are outside this grammar.

### Scalar and array index builds

Scalar and array index builds use durable brackets of at most 64 postings and one final definition
publication (#1808). Beyond resident catalog state, it retains an exact-size snapshot of existing
name references, one run of keys, which takes up to half of the grant and is sorted before it is
inserted, and one document's extracted keys. UNIQUE validation walks adjacent built keys and retains
no collection-wide key set. All build reservations share StatementMemoryBudget and CD05018; a failed
build abandons its owner. DROP INDEX retains old trees for pinned snapshots and reclaims their exact
owners after the safe horizon.

A full-text index build charges the words of all documents to the same budget. An engine with a root
path moves them to temporary files when the budget is used up, so the size of the collection has no
limit there. The build then fails with CD05018 only when one document does not fit in the memory
that is left or when the temporary space is full.

Within one document, a build fails at the first bad value in navigation order. Raw
`{"a":"\uD800","b":1.0000000000000000000000000000001}` under `(a,b)` raises
InvalidOperationException for the invalid string.
Invalid property names, which only raw writes can store, are admitted by a build; later PUT
and DELETE of that document throw.

During CREATE UNIQUE INDEX, extraction validates every key before the completed tree is walked for duplicates. A non-scalar key (CD02021) or oversized key (CD02026) anywhere therefore refuses before a duplicate (CD03020); the offending row can differ from name-order duplicate checking.

| Build state | First refusal |
|---|---|
| Name snapshot | 24 + 8 × name count, plus other live build state, exceeds the statement grant |
| One document's JSON/keys | The extraction workspace and one key exceed the grant; a run that is in the way is inserted first and gives its memory back |
| Duplicate valued UNIQUE keys | CD03020 after the tree is built; NULL and MISSING remain distinct |
| Oversized scalar component plus an empty or fully filtered array comprehension | No key is formed, so no CD02026; a formed key beyond 1024 bytes refuses CD02026, as on PUT. A later non-scalar UNIQUE component still refuses CD02021 first |
| Default 64 MiB grant; one document with a 20 MiB ASCII name in variants; WHEN v.name = 'x' or != 'x' | = and != build, comparing without decoding the name; ordered comparisons (<, <=, >, >=) reserve decoded string space first and refuse CD05018 before decoding. Transient WHEN scratch is charged as a per-document high-water mark, so repeated comparisons retain only their largest single comparison |
| Key components or WHEN string-comparison operands with invalid UTF-8 or unpaired surrogate escapes, including oversized and later components | InvalidOperationException, as in ordinary maintenance; validation allocates no decoded string |
| Raw OpenWrite content with an accessed number that cannot round-trip exactly as Decimal | CK06003, including rounded or underflowed values; duplicates and numbers outside accessed paths are not validated by a build |
| Default 64 MiB grant; one document `{"v":1,"a":[0,...]}` with 1,400,000 zeros; `CREATE INDEX ix ON items(v)` | CD05018: cumulative pooled DOM growth buffers plus content and other live build state exceed the grant, even though `a` is unindexed |
| 64 KiB grant; one `one` document `{"arr":[0,...,N-1]}`; `CREATE INDEX ix ON items(DISTINCT ARRAY v FOR v IN arr END)` | N=336 succeeds; N=337 is the first CD05018, from extraction/key state alongside the first keys of the run |

A one-document scalar build fits 64 KiB; 128 small documents build under 16 KiB. A default 64 MiB engine builds 250,000 small documents and one document with 10,000 array keys. These are measured examples, not fixed population limits.

Leading MISSING omits the entry unless the leading scalar key has INCLUDE MISSING. Components sort MISSING, NULL, FALSE, TRUE, numbers, ordinal
strings, arrays, objects; full predicates always filter seek candidates. UNIQUE keys containing
any NULL or MISSING do not conflict (PostgreSQL NULLS DISTINCT, diverging from Cohesion SQL).
Duplicate valued scalar keys fail CD03020 (23505), naming index and collection without key data;
array/object UNIQUE components fail CD02021 naming index and path. A valued key that another
transaction freed after the snapshot of a SNAPSHOT transaction gives CD04102, because that snapshot
still shows the document that had it. Constraints are immediate
per row, so key swaps may fail. A failed explicit transaction requires RollbackAsync before reuse.
The wire uses ExecutionFailure (6) without a protocol change and keeps the connection usable.
The path-count cap reports CD00009 at the 33rd key (CD03022 for a directly constructed AST). Duplicate/empty keys, expressions, wildcards, ASC/DESC, partial
WHERE receive CD00002. ALL array keys get one CK00001 at ALL.
The catalog uses v8 index records and refuses v1/v2/v3/v4/v5/v6/v7 indexes before recovery writes.
There is no upgrade path or legacy reader. Composite seeks support a leading equality prefix
and one range on the next path. Bounded snapshot-visible probes rank candidate cost first;
ties use prefix length, range, UNIQUE, then ordinal name. Comparable complete inputs may
intersect document identities before JSON reads. The full predicate always filters candidates.
EXPLAIN exposes the chosen IndexSeek or IndexIntersection and index-entry estimates, including
incomplete lower bounds and the intersection's minimum-input upper bound. It does not execute
the data statement; actual_rows remains NULL. No persisted statistics or ANALYZE command is added.

One key may instead be `DISTINCT ARRAY v.p FOR v IN arr [WHEN cond] END` (#1530).
Scalar keys may precede or follow it. The source must be a document path and the mapping a path
rooted in the variable (or that variable itself). WHEN supports element-path comparisons to
NULL, Boolean, Decimal or String literals, IS NULL/MISSING, AND, OR and NOT. Parameters,
computed mappings/sources, functions and other WHEN expressions are excluded. Text numeric
literals bind directly to Decimal, including `1.0`; CLR Single/Double constants in a direct AST
are refused. WHEN has at most 32 levels and 128 predicate nodes (a negated presence test counts
as NOT plus the test). Binding failures use CD01028, unsupported constants CD02027, restricted
expression failures CD03027 and predicate size failures CD03028, all located before catalog writes.
An element-relative projection or WHEN path beginning with a subscript (v[0]) is CD03027.
Multiple array keys and UNIQUE array indexes use CD03025. INCLUDE MISSING is a leading scalar-key suffix.
PATH/PATHS render normalized array keys with a canonical `v` binding and a quoted source root.
Source, projection and WHEN path segments containing punctuation, keywords, Unicode or quotes
are quoted individually, preserving typed catalog definitions as executable DDL.

Top-level conjunctive ANY/SOME predicates match source/projection paths independently of variable
names. An IN list on the element seeks each of its values. Separate ANY scopes keep separate
witnesses. Direct document-path UNNEST (including LEFT
when a mandatory element comparison rejects its synthetic MISSING row) can also use an array
index. Dependent sources, EVERY, NOT ANY, OR-only element predicates and presence tests alone
remain scans unless another usable scalar index applies. Every index WHEN condition must be
implied by matching normalized element conjuncts; reversed comparisons and negated presence
tests normalize, but broader inequality inference is not performed. A scalar prefix alone never
makes an array index complete for empty/filtered arrays.

Candidates deduplicate by document identity before fetching. The complete predicate always
executes as a residual, rejecting cross-element false positives. UNNEST then expands the stored
array with its original element multiplicity: `[1,1,2]` still produces three rows. EXPLAIN prints
DISTINCT ARRAY keys, `distinct_documents=True; array_residual=True`, and posting-count estimates.
Queries without grouping and windows stop after OFFSET + LIMIT residual survivors when unordered or
ordered solely by META().id (including a projection alias), ASC or DESC, or in a proven scalar index
order (#1632). This limits content
fetches, not candidate metadata or index probes. The benchmark category = X AND any variant price
<= Y shape with a `(category, DISTINCT ARRAY v.price FOR v IN variants END)` index has no residual
rejections and fetches at most OFFSET + LIMIT documents in identity order. Among 256 candidates,
LIMIT 50 reads 50 documents; OFFSET 20 LIMIT 50 reads 70, in either direction. Interleaved rejections
read 99/139 ascending and 100/140 descending: at most 2 * (OFFSET + LIMIT) for this half-qualifying
shape. Arbitrary residuals have no such ratio. A matching stock WHEN fetches one document for the
selective price/stock probe; its unfiltered counterpart rejects 1,000 cross-element false positives
after 1,001 fetches. WHEN alone guarantees no ratio for additional residuals or other orderings.
These are local probes, not an SF10 run.
The syntax/matching basis is [Couchbase array indexing](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/indexing-arrays.html);
the DISTINCT-only, scalar projection and no-UNIQUE restrictions are Cohesion's approved boundary.

### Lists and document ids (#2321, #2322)

```sql
SELECT * FROM notes AS n WHERE n.userId IN ('u1', 'u2');
SELECT * FROM notes AS n WHERE n.userId IN $users;
SELECT * FROM notes AS n WHERE n.userId IN (SELECT RAW META(u).id FROM users AS u WHERE u.active);
UPDATE notes AS n SET n.seen = TRUE WHERE META(n).id IN $ids;
```

With an index on `userId`, the first three statements seek it once for each distinct value. The
last statement reads the named documents and needs no index, and `META(n).id = $id` does the same
for one document. The list may hold values and parameters, or be one array or a subquery without
outer references. The rules for NULL, MISSING, mixed types and `1.0` against `1` stay those of IN
above, and the full predicate filters what the access finds.

A list that depends on the document, NOT IN, a condition below OR and a list with a function call
stay filters. So does a list with an array or object on an indexed path. EXPLAIN shows
`IndexSeek` with the number of values, `KeyLookup` with the number of ids, or `DeferredAccess` when
a subquery supplies the list, because EXPLAIN runs no subquery. The
[engine design](../../Assimalign.Cohesion.Database.Documents/docs/DESIGN.md#lists-and-document-ids-2321-2322)
describes the estimates.

### Values of an outer document

```sql
SELECT u.name, (SELECT RAW o.total FROM orders AS o WHERE o.user = META(u).id) AS totals
FROM users AS u;
SELECT * FROM users AS u
WHERE EXISTS (SELECT 1 FROM orders AS o WHERE o.user = META(u).id AND o.total > u.credit);
SELECT u.name, (SELECT RAW g.name FROM teams AS g WHERE META(g).id IN u.teams) AS teams
FROM users AS u;
```

A subquery that compares an id or an indexed path with a value of an enclosing row reads only the
documents that this value names, for each row anew. The first two statements seek an index on `user`
once for each user, and the third reads the teams by their ids. The comparisons are those that work
with a constant: `=`, `<`, `<=`, `>`, `>=`, BETWEEN, IN and LIKE, also for the elements of an array
index. NULL, MISSING and an id that is no text read no document. A value that more than a third of
the collection has stays a filter. EXPLAIN shows `DeferredAccess` with
`chosen=for_each_outer_document`.

A condition below OR or NOT, a value that calls a function and every condition beside SEARCH stay
filters. An error in another condition is raised only where a document that was read reaches it, and
the indexes decide which documents these are.

### Ranges of document ids (#2323)

```sql
SELECT * FROM notes AS n WHERE META(n).id >= 'a' AND META(n).id < 'b';
SELECT * FROM notes AS n WHERE META(n).id > $last ORDER BY META(n).id LIMIT 100;
DELETE FROM notes AS n WHERE META(n).id BETWEEN $first AND $last;
```

`<`, `<=`, `>`, `>=` and BETWEEN on the document id read only the documents whose ids lie in the
range. Ids compare by their UTF-16 code units, as they do in ORDER BY. The other side is a text that
no document changes, such as a literal or a parameter, and AND combines several limits. With `$last`
as the last id of the page before, the second statement reads the next page and nothing before it,
where OFFSET reads all documents up to the page.

EXPLAIN shows `KeyRangeScan` with the limits. An index that finds fewer documents than the range
holds is read instead, and `id_range=` on it shows that it keeps only ids of the range. A condition
below OR or NOT, and a limit with a function call or a subquery stay filters. `LIKE 'ab%'` is a
range as well, from `ab` up to `ac`, on the document id and on an indexed path. The pattern must
begin with a text, and no document may change it. The [engine
design](../../Assimalign.Cohesion.Database.Documents/docs/DESIGN.md#reading-in-portions-and-ranges-of-ids-2323)
says what a statement keeps in memory while it reads.

### Selects that read no document

```sql
SELECT COUNT(*) FROM notes;
SELECT META(n).id FROM notes AS n WHERE META(n).id LIKE '%-draft';
SELECT COUNT(*) FROM users AS u WHERE META(u).id NOT IN (SELECT RAW n.userId FROM notes AS n);
```

The number of the documents, their ids and their versions are known without their content. A select
that uses nothing else, in any clause, reads no document, and EXPLAIN shows `content=not_read`. The
last statement reads `notes` and not `users`. One path of a document in any clause, `SELECT *`,
UNNEST, a join or GROUP AS brings the reads back. The exact rule is in the
[engine design](../../Assimalign.Cohesion.Database.Documents/docs/DESIGN.md#selects-that-the-catalog-answers).

### INCLUDE MISSING and ordered index execution (#1632)

`CREATE INDEX ix ON items (score INCLUDE MISSING, category)` includes leading-MISSING
records using the existing v3 flag; INCLUDE is contextual. The suffix belongs inside the key
list on the first scalar key, following [Couchbase](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/createindex.adoc#L317-L330).
It is invalid on later keys or after the closing parenthesis. Direct AST leading-array definitions
still receive CD03025. COHESION_SCHEMA.INDEXES exposes INCLUDE_MISSING and renders the suffix
in PATH and PATHS[0], making the key list reusable as DDL. No format or wire bump is needed.

EXPLAIN reports order_eligible and order_reason on the selected access and one
IndexOrderCandidate per visible index, including ORDER BY-only candidates. Eligible candidates
report forward/reverse direction, equality prefix, complete equal-key buckets and the document
identity tie break. Ordinary sparse indexes need a mandatory predicate proving that leading
MISSING cannot qualify. AND needs either proof, OR needs both; direct presence tests and direct
comparisons are recognized. Calls and computed paths establish no proof. ORDER BY must match
consecutive leading keys after optional equality-fixed keys, with one direction for varying keys.
Nondefault null placement requires proof that both unknowns are excluded. Arrays, grouping,
DISTINCT, UNNEST, nonindex expressions and intersections retain their stated fallback reasons.

Lossy array/object values never establish ordering. UNIQUE enforces scalar keys; direct scalar
comparisons or NULL/MISSING tests can also prove a domain. Otherwise a snapshot-visible,
one-entry/32-page existence probe checks complex tags on the first varying component, without
fetching documents. A visible match stops immediately; an invisible first entry leaves the domain
unproven. Incomplete probes and later varying components without a scalar proof report
scalar_domain_unproven. This deliberately conservative fallback needs no new diagnostic.
Ordering reuses the ordinary access analysis; every structural and predicate proof runs before
probing. Rejected ordinary plans allocate no EXPLAIN candidate graph.
A shorter ORDER BY than the physical key still requires a complete equal-ORDER-BY-prefix bucket,
including all trailing physical components, before identity sorting and LIMIT termination.
Execution consumes a proven scalar index in forward or reverse order and elides the result
sort. The existing predicate chooser's eligible index wins; otherwise the first eligible index
in ordinal name order wins. When the predicate names few documents, they are read and sorted
instead, and EXPLAIN reports few_documents. Intersections retain their identity merge and
fallback sort.
The catalog cursor uses the statement snapshot and releases every page/latch before returning
metadata. It materializes one complete equal-ORDER-BY-prefix bucket, including trailing physical
components, then emits that bucket in ascending document identity order in either scan direction.
The full WHERE predicate filters this stream without changing its order. Bucket metadata, keys and
identities charge the existing statement memory budget; cancellation and failure release the cursor
and reservations. When a bucket needs more than half of the memory that is left, the statement gives
the index up and sorts (#2323).

LIMIT/OFFSET stop after OFFSET + LIMIT residual survivors. LIMIT 0 opens no cursor. One next-bucket
entry establishes completeness, and the B-tree may already have read ahead in its bounded batch.
EXPLAIN reports consumed=True; sort=elided on the selected access and candidate.
VALUE/RAW ordering by its projected expression retains sorting unless MISSING is rejected,
because projection promotes MISSING to NULL and changes equal-key ties (value_missing_becomes_null).
Other candidates retain consumed=False and their eligibility/selection reason; the root describes
sort retention and its reason. EXPLAIN remains nonexecuting and actual_rows remains NULL.

Conformance compares 504 generated index/predicate/order combinations across eight paging
windows (4,032 exact comparisons), with complete duplicate buckets, residual rejections,
scalar extremes, MISSING/NULL, escaped strings and trailing coarse tags. Controlled concurrent
insert/update/delete/index replacement tests cover autocommit, Snapshot and ReadCommitted,
plus own writes, rollback and cancellation. InMemory/TCP and the NativeAOT consumer exercise
consumption and paging without new API, wire or disk formats. Star paging regressions cover
both directions and the 256 KiB statement budget; rejected-shape allocation guards cover complex
values, mixed directions, unproven MISSING, later scalar domains and array indexes.

Conformance lives in OqlSqlppBasisTests, OqlKeywordDispositionTests, DocumentMissingTests,
OqlExecutionConformanceTests, DocumentQueryTests and DocumentMissingWireTests. The wire tests
exercise both InMemory and TCP; the recovery fixture also executes IS MISSING under NativeAOT.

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

## Documents diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

## Model failure producer completion

OQL syntax and evaluation are unchanged. Engine state and result-access refusals carry the
[model producer diagnostics](../../Assimalign.Cohesion.Database.Documents/docs/DESIGN.md#model-failure-producer-completion);
the existing wire formatter includes the code once and keeps exception detail code-free.
The engine reports catalog failures through `DatabaseException.Diagnostics`.
No SQLSTATE mapping, protocol version or storage format is added.

## Engine-registered function calls

An engine builder may register native application scalar and aggregate implementations through
`Functions.Add`. Names follow unquoted identifier grammar and compare ordinally ignoring case.
Registrations are engine-wide, frozen before startup, and cannot replace native or reserved names.
Application overloads require disjoint arities. No CREATE FUNCTION syntax, scripting runtime,
persistent function definitions or wire message type is introduced.

Ordinary request/text/wire execution accepts named calls and resolves them against the executing
engine. Standalone parser defaults retain unknown-call CD00008 and known native arity CD00006;
the parser's explicit deferred-binding mode supports engine request parsing. Missing registrations
still fail with CD00008 before reading rows. Scalar/aggregate placement, literal kinds and grouped
expressions are validated from the function catalog, with declared result types retained for
empty/paged results. Calls remain excluded from VALUES and index seek bounds.

Native scalars and aggregates use the same validated invocation and protected-core family as
application functions. META and lazy COALESCE/IFMISSING/IFNULL/IFMISSINGORNULL remain grammar
forms. NULL/MISSING truth rules, Unicode operations, size limits, transaction clocks, native
arithmetic/domain codes, index selection and rollback semantics retain the existing contract.
External callback/result/accumulator failures use CD05017; structured diagnostic messages remain
unprefixed and the wire carries structured diagnostics. DatabaseException, out-of-memory, insufficient
stack and actual statement cancellation retain their identity; application I/O, storage and timeout
exceptions use CD05017 and leave the wire session reusable. No SQLSTATE or format/version bump.

Typed callback JSON parameters accept arrays and objects, not primitive JSON values. Wrong-kind
literals fail planning, while incompatible stored values yield scalar NULL or skipped aggregate
inputs. Typed integer input conversion uses CD02008 for fractional values and CD02007 for values
outside the declared CLR integer range; the callback is not invoked. An overflow thrown by the
callback itself remains the external-function diagnostic CD05017.

Engine requests admit named calls and resolve them against the executing catalog. An unknown
name retains CD00008 but now fails during binding/execution: the wire category is ExecutionFailure,
and no StatementParseFailed event is raised. Standalone parsers retain unknown-name parse
diagnostics. This changes error categorization, with no frame-layout or protocol-version change.
