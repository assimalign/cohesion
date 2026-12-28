# Graph schema migrations

## Family map

The extension library references both the engine and the declaration library.
Both use the same GQL representation.

```mermaid
flowchart LR
    Migrations["Database.Graph.Schema.Migrations"] --> Engine["Database.Graph"]
    Migrations --> Schema["Database.Graph.Schema"]
    Engine --> Language["Database.Graph.Language"]
    Schema --> Language
```

| Project | Responsibility |
|---|---|
| `Assimalign.Cohesion.Database.Graph.Schema.Migrations` | Register one callback and compute the missing statements |
| `Assimalign.Cohesion.Database.Graph.Schema` | Check the C# declaration and supply its GQL commands |
| `Assimalign.Cohesion.Database.Graph` | Provide the live catalog, enforce ownership, validate data and run each statement |
| `Assimalign.Cohesion.Database.Graph.Language` | Parse the graph type definition and render canonical commands |

## Read the database at the callback's turn

At registration, `Schema` accepts a validated `GraphSchema` or calls
`GraphSchema.Create` with the database name and the supplied callback. This
checks the named properties and indexes before any startup statement can
commit. A weak table keyed by database builder prevents a second registration.
`Schema` registers a single `Script` callback. It sees all statements committed
by earlier callbacks and named scripts, including data repairs. The engine supplies the ordinary
session for reading, disposes it, and either applies the list as the declaration
or refuses pending work in Verify mode.

`SHOW CURRENT GRAPH TYPE` supplies a definition that `GqlQueryParser` parses
once. No row means there are no elements. `SHOW INDEXES` supplies the fields
of each index command. A full-text index has one row per target and property.
The reader groups by index name and takes the ordered properties from one
target. `SHOW OBJECT OWNERSHIP` distinguishes objects with the same name by
kind. Constraints never enter the comparison.

The live definitions and their owners describe all the work that remains.
Schema statements never delete a node or edge. Even an older program can ask
for its own declaration again, subject to the data and rules now present.
The comparison stores no schema version, hash, declaration or history table. If the build
stops between commits, the next start compares what actually committed.

## One change of the graph type

The comparison takes only the declaration and the captured state. It matches
node types by identifying label and edges by relationship type. It compares
the canonical text of a command containing one element. Property order and
identifier quoting follow the language renderer.

One ADD, ALTER or DROP covers changes of a single kind. Mixed changes need
one SET containing the desired elements and all undeclared ad hoc elements.
No command sets the mode. This lets the engine validate a complete proposed
type, including edge endpoints, and commit any numeric conversions with it.
If a rule fails, the statement changes neither the type nor the data.

SET preserves the owner of an unchanged element. Only ALTER can take over
an identical ad hoc element. A separate ALTER takes all such elements, after
the content change. A start that a rule stops therefore leaves every owner
as it was, and an older program does not drop a type it never declared.
Changing an element's content assigns it to the declaration directly.

## Indexes and other rules

Index drops wait until the type change succeeds. A rejected property rule
therefore leaves the indexes alone. An owned index stays if its name and
canonical command match. Each declaration supplies the index name explicitly.
Changing only that name drops the owned index and creates one under the new
name. Neither action changes the graph type. The declaration leaves the POINT
extent to the engine and `SHOW INDEXES` omits it. A matching owned POINT index keeps its
bounds, including bounds chosen by a script.

An ad hoc index stays unless it occupies a declared name or the single exact
or text slot for a label and property of that kind. All drops precede all
creates so those names and slots are free. Creates follow declaration order.
Ad hoc elements and named constraints can still prevent a type change. The
engine reports the offending rule to the caller.

**Callback statements act for the declaration.** A separate callback that
creates a node type, edge type or index beside `Schema` creates an owned
object. The next comparison drops it if the declaration omits it. That
comparison can happen in the same build.

A named script also has authority to change owned objects. It preserves
the owner of a type it changes and creates ad hoc objects. An independent
index it creates stays unless it conflicts with a declared index. The engine
records a named script with its statement. That record has no role in the
schema comparison.
