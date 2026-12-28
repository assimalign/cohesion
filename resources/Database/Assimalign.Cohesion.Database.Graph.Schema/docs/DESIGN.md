# Graph schema declarations

## Boundary

`GraphSchema` describes how to create the declared elements and indexes in an
empty database. The declaration has no connection, catalog access or execution
state. A caller can inspect `Name` and `Statements` without loading the engine.
[Graph.Schema.Migrations](../../Assimalign.Cohesion.Database.Graph.Schema.Migrations/docs/OVERVIEW.md) compares these commands with the live database at each start and applies the differences.

Each arrow points to a direct project reference.

```mermaid
flowchart LR
    Schema["Database.Graph.Schema"] --> Root["Database"]
    Schema --> Language["Database.Graph.Language"]
    Schema --> Types["Database.Types"]
```

| Project | What the declaration uses |
|---|---|
| `Assimalign.Cohesion.Database` | `DatabaseName` and the `DatabaseException` base |
| `Assimalign.Cohesion.Database.Graph.Language` | GQL commands, graph elements, property types and statement rendering |
| `Assimalign.Cohesion.Database.Types` | `Diagnostic` and `DiagnosticSeverity` |

The public GQL commands carry the endpoints, property types, index names and
options needed for comparison. The declaration keeps no second document to
serialize or hash. The [example](OVERVIEW.md) shows how to run the commands.

## Construction and validation

`GraphSchema.Create` runs the callback once. The author supplies labels,
relationship types, endpoints, properties and index names as strings. The
property builder maps each type method directly to a `GqlSchemaPropertyType`.
Every property starts nullable. `NotNull()` sets the required flag independently
of the type. This path needs no runtime type discovery or code generation.

Node and edge builders share an internal `ElementBuilder` with a case-sensitive
property table. Their index builders expose different choices because only a
node can have an exact or text index. Each index refers to the same element's
property table. The declaration checks every field, including each full-text
field. Exact indexes cannot store points or vectors. Text and full-text indexes
need strings, point indexes need points and vector indexes need vectors.
Search indexes skip incompatible values in the engine, so an incompatible
property would never contribute a match.

Invalid arguments fail at the call. The builder registers declaration checks
in call order and runs them once all elements are complete. An edge can refer
to a later label and an index can refer to a later property. A missing reference
keeps its position among duplicate names, missing or repeated type and kind
choices, and incompatible index targets. Each error contributes one `CG03101`
diagnostic to the same `GraphSchemaException`.

Each element closes when its callback returns. Retained builders cannot change
the properties or indexes after that point. A full-text index copies the field
list when the author supplies it. The result contains read-only collections and
retains no callbacks.

## Statement order

A nonempty declaration emits one `ALTER CURRENT GRAPH TYPE ADD` so both ends of
every edge are present together. The language renderer quotes identifiers and
orders the type members. Each `Index(name)` reserves its name and position
across the graph, including nested callbacks. One `CREATE` per index follows
in that order. Explicit analyzer and similarity values keep the text independent
of database defaults. The parser and engine enforce their own limits when the
statements run.

## Definitions expressed in GQL

| Definition | Why it needs GQL |
|---|---|
| Implied labels | A node declaration has one identifying label and no implication rules. |
| `CLOSED` | The mode governs the entire graph, including elements outside the declaration. |
| An endpoint for any node or for a label that is not a node type | `Edge` names declared nodes, so each endpoint is the label of a node type in the declaration. |
| Named constraints | `NotNull()` and property types are part of an element definition. They have no separate constraint identity. |
| A full-text index across labels | A full-text index names properties of one node or edge type. |
| A point extent | The builder leaves the bounds to the engine. GQL can supply a coordinate range. |
