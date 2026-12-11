# Assimalign.Cohesion.Database.Documents.Language

This package parses the Documents engine's declared SQL++ profile, retaining the OQL name, into typed statement and
expression trees. It provides `OqlLanguageProfile`, stable `OqlClauses` names, `OqlQueryParser`,
`OqlQueryStatement`, `OqlTransactionExpression`, `OqlTransactionCommand`, `OqlTransactionIsolation`,
`OqlQueryExpression`, `OqlSelectExpression`, `OqlSetOperationExpression`, `OqlInsertExpression`, `OqlUpsertExpression`, `OqlUpdateExpression`, `OqlUpdateAssignment`, `OqlDeleteExpression`, `OqlMetaExpression`, `OqlObjectExpression`, `OqlCreateCollectionExpression`, `OqlDropCollectionExpression`,
`OqlCreateIndexExpression`, `OqlDropIndexExpression`, and expression nodes
for projection, filtering, grouping, aggregates, ordering, nested properties, and array access. GROUP BY terms accept aliases with or without AS; GROUP AS retains binding-wrapper arrays, including group-term aliases, for SELECT, HAVING and ORDER BY. LETTING remains unavailable.
OVER and WINDOW support ranking, navigation, built-in and registered aggregates, FIRST_VALUE, LAST_VALUE, NTH_VALUE and RATIO_TO_REPORT. Named windows, ROWS, numeric-offset RANGE and GROUPS frames with optional exclusion, null treatment and NTH_VALUE direction are retained in the public AST.
One immutable standard-function table declares META, eleven aggregates, twelve window functions and 34 SQL++ scalars, with
ALL/DISTINCT aggregate metadata, native parse-time arity checks and static result types used by native registrations. The standalone
parser default reports CD00008 for unknown calls; engine requests defer additional named calls to
the executing engine's function catalog.
`OqlMergeExpression` and its sealed source/action records describe Couchbase lookup and key-equality
ANSI MERGE, with canonical rendering, action WHERE clauses and RETURNING. The language profile
advertises both executable forms. EXPLAIN shows their source, key access and actions.
MERGE remains contextual, including as an unquoted FROM alias.
BEGIN/START, COMMIT, ROLLBACK and named SAVEPOINT/RELEASE/ROLLBACK TO execute on in-process and wire sessions. Snapshot is the default;
explicit SNAPSHOT and READ COMMITTED are supported. Wire sessions negotiate transaction status;
pool return rolls back open or failed work and discards peers that cannot certify a clean session.
OQL collection/index DDL is refused in an explicit transaction (CD04105). See DIALECT.md for
exact spellings, fault recovery and named savepoint scope semantics.
UNION/INTERSECT/EXCEPT [ALL] combine query values with Couchbase's equal, left-associative set precedence.
Parentheses own operand ordering and paging; the compound owns its final ORDER BY/LIMIT/OFFSET.
The closed query-expression family covers SELECT and compounds in expression subqueries, derived FROM
and INSERT/UPSERT SELECT, including correlated operands. DIALECT records T3-30 headers and diagnostics.
SELECT LIMIT/OFFSET accept signed integer literals or parameters in either order, with non-negative
Int64 values and CD00007 for invalid counts. LIMIT and OFFSET are reserved field names; quoting
or a preceding dot keeps them usable, and AS labels still accept them.
Key-only INNER/LEFT JOIN and NEST use right-hand META(alias).id equality with explicit or implicit
aliases. Unaliased collections bind their names everywhere; system sources bind their last segment
as written. They compose with subqueries, grouping, paging and synthetic/qualified
stars. Bindings retains the ordered OqlUnnestExpression/OqlJoinExpression AST family; DIALECT
records the lookup-NEST unknown-key table and deferred general predicates.
Chainable INNER/LEFT UNNEST, ANY/SOME/EVERY ... SATISFIES ... END and array-value IN execute.
`OqlSelectExpression.Unnest`, `OqlUnnestExpression` and `OqlQuantifiedExpression` retain the
bindings. The new words remain contextual; END retains its existing reservation. See the
[array contract](DESIGN.md#array-bindings-and-quantified-predicates-1136) for scope and truth rules.
ARRAY/FIRST comprehensions retain one lexical IN binding in `OqlComprehensionExpression`, with
optional WHEN filtering. ARRAY omits mapped MISSING values; FIRST returns the first qualifying
mapping or MISSING. They compose with current scalar contexts, including RETURNING and registered
arguments; the [comprehension contract](DIALECT.md#array-and-first-comprehensions-1728) lists defaults.

```csharp
var parser = new OqlQueryParser();
var statement = (OqlQueryStatement)parser.Parse(
    "SELECT p.name, p.orders[0].total AS total FROM people p WHERE p.age >= $minimum ORDER BY p.name");

// Check statement.Diagnostics for errors before passing its AST to planning.
var query = statement.OqlExpression;
```

The package references only the shared `Assimalign.Cohesion.Database.Language` package. The
Documents engine supplies catalog binding, planning, and execution. Collection sources and index DDL address
database-local collections in the session's database; derived and expression sources compose further SELECTs.
`CREATE COLLECTION [IF NOT EXISTS]`,
`DROP COLLECTION [IF EXISTS]`, `CREATE INDEX`, and `DROP INDEX` use the same
parse-plan-execute path as `SELECT`. `INSERT INTO ... (KEY, VALUE) VALUES` and INSERT SELECT
create externally keyed documents. UPSERT uses the same forms to insert or wholly replace. `META([alias]).id` and `.version` expose stored identities
and versions independently of JSON content. `DELETE FROM collection [AS? alias] [WHERE expression]`
deletes snapshot-selected documents and retains the collection and indexes. EXPLAIN accepts
SELECT, INSERT, UPSERT, UPDATE and DELETE. UPDATE accepts SET and/or UNSET over nested properties and
array indexes; SET-to-MISSING removes a property. RETURNING named expressions or RAW/VALUE return each affected image with the mutation count.
DELETE returns the pre-image; the other writes return the stored post-image. Projection,
serialization or budget failure rolls back writes before any results are exposed.
USE KEYS, OBJECT transformations, multiple bindings, position variables, WITHIN and UPDATE/DELETE LIMIT remain deferred.
`DEFINE` is recognized statement-initially, and `ELEMENT` / `FLATTEN` in call position, to
produce `CK00001`; all three remain usable field names. SELECT expression subqueries return arrays; EXISTS and IN (SELECT RAW ...) execute.
Derived FROM requires an alias with optional AS. Expression sources iterate arrays,
parameters and subqueries; their explicit aliases require AS. OqlSelectExpression.Source retains
the FROM expression. Lexical correlation and subqueries in DML execute; see DIALECT.md.
MISSING has its own AST node, distinct from NULL, and `IS [NOT] MISSING` / `IS [NOT] VALUED`
are executable presence predicates. NIL remains a NULL synonym.

See [DESIGN.md](DESIGN.md) for the supported-clause matrix, statement/expression grammar,
diagnostics, scope restrictions, and extension rules. Co-located Shouldly tests provide the
parser and lexer conformance corpora.

## Access estimates (#1527)

The engine costs competing equality-prefix/range paths using bounded snapshot-visible B+Tree
probes and may intersect selected identity sets before JSON reads. EXPLAIN retains its existing
grammar and nonexecuting contract, naming IndexSeek/IndexIntersection with entry estimates or
explicit bounds in the existing nullable count columns. actual_rows remains NULL; EXPLAIN ANALYZE
and standalone ANALYZE remain unsupported in OQL. No persisted statistics or language AST changes.

## Documents diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

## Debugger inspection (#1470)

AST debugger views use stored properties without sorting diagnostics, indexing caller collections or initializing parser profiles.

Eligible types follow the [Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md) debugger display/proxy rules. Views are private and read-only; inspection does not change the public API, execution paths, error contracts, storage formats or protocol bytes.

## Engine-registered function calls

OqlQueryParser's optional allowUnregisteredFunctions mode admits named-call ASTs for engine
binding while its default retains standalone CD00008 behavior. Document requests and wire execution
select deferred binding automatically. Native metadata remains private; engine adapters use the existing AcceptsArgument predicate.
