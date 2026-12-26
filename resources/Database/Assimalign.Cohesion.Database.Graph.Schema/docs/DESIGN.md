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
    Schema --> Protocol["Database.Graph.Protocol"]
    Schema --> Types["Database.Types"]
```

| Project | What the declaration uses |
|---|---|
| `Assimalign.Cohesion.Database` | `DatabaseName` and the `DatabaseException` base |
| `Assimalign.Cohesion.Database.Graph.Language` | GQL commands, graph elements, property types and statement rendering |
| `Assimalign.Cohesion.Database.Graph.Protocol` | `GraphPoint` |
| `Assimalign.Cohesion.Database.Types` | `DatabaseVector` and diagnostics |

The declaration says what to create. It does not read a live graph or work out
a change to one. Code that compares the two needs nothing more than the public
commands: they carry the endpoints, property types and index options. So there
is no second document to serialize or hash. The [example](OVERVIEW.md) shows an
application that chooses the database and runs the commands.

## Construction and validation

`Create` is the only construction path. It returns a complete declaration so
every consumer can rely on the same checks. An invalid argument fails at the
call that supplied it. For a declaration error, the builder records a diagnostic
and continues. An edge can precede its endpoints, so the builder holds the
place of each missing endpoint until all labels are known. It discards resolved
references and reports the remaining errors together in source order.

Node and edge builders share the member selection and property mapping in
`ElementBuilder`. It reads the selector's direct member expression, looking
through the conversion that boxes a value. It never executes a getter, compiles
an expression or enumerates the members of the model. Mapping by the member's
type makes nullable value types and the underlying type of an enum explicit.
The numeric choices follow [numeric store assignment](../../Assimalign.Cohesion.Database.Graph.Language/docs/DIALECT.md#numeric-store-assignment).

Each element callback ends by detaching its builder and capturing its properties.
The schema closes the outer builder when the callback returns. The result keeps
read-only collections, including the full-text fields in selector order. It
retains no user callbacks or selector arrays.

## Statement order

A nonempty declaration emits a single `ALTER CURRENT GRAPH TYPE ADD` so both
ends of every edge are present together. The language renderer quotes identifiers
and orders the type members. Each index follows in its own `CREATE` statement
in call order. The builder checks the final generated names across all elements
because different component names can produce the same joined name. Explicit
analyzer and similarity values keep the text independent of database defaults.
The language parser and engine enforce their own limits when the statements run.

## Definitions expressed in GQL

| Definition | Why it needs GQL |
|---|---|
| Implied labels | A node declaration has one identifying label and no implication rules. |
| `CLOSED` | The mode governs the entire graph, including elements outside the declaration. |
| An endpoint for any node or for a label that is not a node type | `Edge` names declared nodes, so each endpoint is the label of a node type in the declaration. |
| Named constraints | `Required` and member types are part of an element definition. They have no separate constraint identity. |
| A full-text index across labels | An index callback selects fields on a single node or edge type. |
| A point extent | A point selector identifies the property. The bounds depend on the data's coordinate range. |
