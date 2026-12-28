# Assimalign.Cohesion.Database.Graph.Language

This package parses the executable Cohesion subset of ISO/IEC 39075 GQL into an AST. It depends on
`Database.Language` for the lexer, parser lifecycle, analyzer pipeline, and diagnostic contracts.
The Graph engine consumes the AST for planning and execution in the session's bound database.

```csharp
var parser = new GqlQueryParser();
var statement = (GqlQueryStatement)parser.Parse(
    "MATCH (a:Person {name: 'Alice'})-[r:KNOWS]->(b) RETURN b.name");
// Inspect statement.Diagnostics before consuming statement.GqlExpression.
```

Selectors ANY/ALL, ANY/ALL SHORTEST and counted SHORTEST paths/groups also parse, bind and
execute with search prefilters and endpoint-pair partitions. See [DIALECT.md](DIALECT.md#path-selectors-1734).
Complete paths render back to GQL through `GqlPathPattern.ToString()`, retaining predicates,
quantifiers and selector/mode semantics across reparsing.

The supported surface is ordered MATCH and OPTIONAL MATCH clauses with clause-local WHERE and
null extension, WALK/TRAIL/SIMPLE/ACYCLIC modes (implicit TRAIL), quantified relationships/subpaths (ISO {m,n}, +, *, Cypher *m..n), and named paths such as
`MATCH p = (a)-[r:KNOWS]->(b) RETURN p`, ISO label expressions such as `(n:(A|B)&!C)`, `(n:%)` and
`-[r:T|U]->`, every directed ISO edge in full and abbreviated form (`->`, `<-`, `-`, `<->`), scalar
Boolean, arithmetic, null/truth, list-membership and string filters and labeled predicates (`n IS NOT LABELED A`, `n:A|B`),
core element/string/math functions, CAST, Cypher conversions, transaction-start CURRENT_DATE/CURRENT_TIMESTAMP,
CASE, COALESCE, NULLIF, correlated EXISTS/NOT EXISTS braced patterns, list/map literals and parameters, lexical list comprehensions, correlated pattern collections, ordered reduce, ALL/ANY/NONE/SINGLE list predicates, open-ended list slices,
subscripts and map/entity property access,
LET and FILTER, FOR (Cypher UNWIND), RETURN ... NEXT and Cypher WITH,
CALL and OPTIONAL CALL with scoped imports, per-row writes, returning bodies and cardinality-preserving units,
read-only UNION, EXCEPT and INTERSECT (DISTINCT or ALL), whole-result lazy OTHERWISE,
with isolated operands; composite conjunctions bind more tightly than NEXT,
RETURN expressions and aliases, DISTINCT/ALL, RETURN * and standalone RETURN,
COUNT, SUM, AVG, MIN, MAX and COLLECT_LIST (Cypher collect), with implicit or ISO GROUP BY,
ORDER BY with ASC/DESC and NULLS FIRST/LAST, OFFSET (Cypher SKIP) and LIMIT,
`INSERT` for graph patterns, SET/REMOVE properties and node labels,
literal-map replacement and D3 merge (`+=`), whole-pattern MERGE with ON CREATE/ON MATCH SET, and restricted or
cascading deletion. Standalone ALTER CURRENT GRAPH TYPE sets, adds, alters or drops node and edge types and closes or reopens the current type. SHOW CURRENT GRAPH TYPE returns its mode and canonical definition. Unsupported features, including the undirected tilde edges, produce
`CK00001`; malformed supported syntax produces stable `GQL` diagnostics, and a Cypher arrow such
as `(a)-->(b)`, which GQL reads as a comment, produces `CG00008`. The parser does not throw for
malformed query text. As in Neo4j, label expressions and predicates have no length or nesting
limit: `:A:B:...`, `A|B|...` and AND/OR/XOR runs are each one n-ary node of any length, and
parentheses nest as deep as the parsing thread's stack allows; deeper text reports `CG00009`
instead of overflowing it.

Named path assignment is supported in `MATCH` and locally in pattern comprehensions. The engine's path request API projects one
bound node, relationship or named path; deleting a path variable or accessing a path property is
rejected by binding. Path results retain the actual traversal entities rather than scalar rows.

Property maps, WHERE operands and RETURN expressions accept `$name` and the Cohesion spelling `@name`.
Both produce `GqlParameterExpression` with a bare name and source span; property-map values
are scalar value expressions, evaluated against the incoming row. See [DIALECT.md](DIALECT.md#named-scalar-parameters) for binding rules.

Standalone CREATE TEXT INDEX [name] [IF NOT EXISTS] FOR (n:Label) ON (n.property) adds
node-property trigram indexes. The engine can seek equality and string predicates, always
rechecks stored strings, and scans for patterns shorter than three Unicode code points.

[Graph.Schema](../../Assimalign.Cohesion.Database.Graph.Schema/docs/OVERVIEW.md)
builds GQL commands directly in C#. For example, declare
`node.Property("name").StringType()` and `node.Index("names").Text("name")`
to include a nullable string in the graph type and create a text index named
`names`. The renderer quotes the names in both statements.

Read [DESIGN.md](DESIGN.md) for the standard decision, exact clause matrix, AST model, bounds,
diagnostic codes, and the conformance corpus's relationship to ISO GQL.

#1533 adds GraphQueryLimits (optional lower MemoryBytes/WorkUnits) for embedded query requests.
The engine defaults are 256 MiB retained memory and 1,000,000 physical work units. Internal read
bindings stream and an unordered LIMIT can stop upstream work; final results remain materialized.
This changes no grammar or wire bytes; remote execution uses the server engine ceilings.

Standalone BEGIN [TRANSACTION] / START TRANSACTION, COMMIT and ROLLBACK parse into GqlTransactionCommand and run through the existing session transaction API, including over Execute (#1540, #1725).
Named SAVEPOINT, RELEASE [SAVEPOINT] and ROLLBACK TO [SAVEPOINT] execute as Cohesion
extensions with nested PostgreSQL scopes (#1726). See [DIALECT.md](DIALECT.md) for name
lookup, retained rollback targets and the model's whole-transaction failure rule.

## Graph diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

## Debugger inspection (#1470)

AST debugger views use stored properties without building query stages, traversing caller collections or initializing parser profiles.

Eligible types follow the [Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md) debugger display/proxy rules. Views are private and read-only; inspection does not change the public API, execution paths, error contracts, storage formats or protocol bytes.

Engine requests can opt into named developer scalar and aggregate calls without passing a
catalog to the parser. The standalone default keeps unknown-name diagnostics; use
GqlQueryParser(allowCustomFunctions: true) to defer name/kind/arity resolution. The immutable
GqlNamedFunctionCallExpression shares generated GraphFunctionName identifiers with the engine.
Native enum ASTs, source spans, star restrictions and special-form grammar are preserved.
Window OVER invocations remain unsupported with CK00001 in either parser mode; over remains
a legal identifier outside invocation positions.
