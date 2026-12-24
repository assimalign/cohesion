# Assimalign.Cohesion.Database.Graph.Schema.Migrations

Declare a graph in C# and let the engine apply the differences each time it starts.
The [schema library](../../Assimalign.Cohesion.Database.Graph.Schema/docs/OVERVIEW.md)
supplies the types, property rules and index names. This package registers the
comparison on the [Graph database builder](../../Assimalign.Cohesion.Database.Graph/docs/OVERVIEW.md#declare-a-database).

## Declare a database

Pass a directory as the first argument. The application opens or creates
`people` there. Its `Person` nodes require a name. The exact index on the
optional email address is called `Person_Email`.

```csharp
using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Graph.Schema;
using Assimalign.Cohesion.Database.Graph.Schema.Migrations;
using Assimalign.Cohesion.Database.Hosting;

var builder = DatabaseApplication.CreateBuilder();
builder.AddGraphEngine("social", graph =>
{
    graph.Options.RootPath = args[0];
    graph.AddDatabase("people", database => database.Schema(schema =>
    {
        schema.Node<Person>("Person", node =>
        {
            node.Required(person => person.Name);
            node.Index(person => person.Email);
        });
        schema.Edge<Knows>("KNOWS", "Person", "Person", edge =>
            edge.Property(knows => knows.Since));
    }));
});

await using var app = builder.Build();
var engine = app.Context.GetEngine<GraphDatabaseEngine>("social");
var database = await engine.OpenDatabaseAsync("people");

sealed record Person(string Name, string? Email);
sealed record Knows(int Since);
```

To reuse a declaration, pass a `GraphSchema` to `database.Schema(schema)`
or call `graph.AddDatabase(schema)` to use the database name in the declaration.
Register one schema per database.

## What happens at startup

The engine asks for work in registration order. At its turn, `Schema` reads
the current graph type, indexes and ownership. It returns the GQL that will
bring them into agreement with the declaration. A matching database needs
no statements. Live sessions can still insert and query data. They cannot
change the definitions the declaration owns.

| Change | What the build does | Effect on stored data |
|---|---|---|
| Add a node or edge type | Adds the new elements together | Checks existing nodes or edges with those labels or types |
| Change properties or endpoints | Alters the affected elements together | Validates existing data and converts numbers that fit the declared type |
| Declare a matching ad hoc element | Takes it over with ALTER | Leaves the values alone |
| Omit an owned element | Drops its definition | Keeps nodes, edges, labels and property values, subject to the remaining rules |
| Combine additions, edits or removals | Sets the complete type in one statement, including unrelated ad hoc elements | Checks the proposed type as a whole |
| Add, remove or change an index | Drops obsolete and conflicting indexes, then creates missing indexes in declaration order | Builds indexes over existing data |
| Change a label name | Removes one type and adds another | Leaves the labels on existing nodes alone |

An ad hoc index gives way if its name is declared. An exact or text index
also gives way to a declaration of the same kind on the same label and
property. A matching owned POINT index keeps its extent. The graph stays
OPEN or CLOSED. Named constraints stay in force.

Set `database.Provisioning = GraphProvisioningMode.Verify` to check a deployment.
The database must exist. If work is pending, the engine refuses the start
with the number of statements and the first statement. It runs none of them.

## When a start stops

A missing value, an incompatible constraint, or an ad hoc edge that still
requires a node type can prevent the change. The engine reports the
database, statement and cause. For example, making Email required on a
graph with a Person missing that property produced this error.

```text
Graph engine 'social', database 'people', statement 1 failed. Node 4 violates the proposed graph type. Property 'Email' is missing or NULL. 'Person' requires a non-null value. Statement: ALTER CURRENT GRAPH TYPE ADD {(:"Person" => {"Email" :: STRING NOT NULL})}
```

The failed type change leaves the definitions, their owners and the data
intact. Each earlier statement has already committed. For example, if an index build fails, the
type change can already be in place. Fix the cause and start again. The
comparison reads the database afresh.

### Fill a property before requiring it

Register a `Script` callback **before** `Schema`. Have it return the repair
statement, for example `MATCH (p:Person) WHERE p.Email IS NULL SET p.Email = 'unknown'`
if that value is valid for the application. Return an empty list when no
nodes need repair. The comparison sees the committed repair. A later callback
cannot help a type change that already failed.

### Rename a label

For an OPEN graph, declare Town in place of Place. A following script can
move the data with `MATCH (n:Place) SET n:Town REMOVE n:Place`. This retains
node identities. Check the endpoint rules before moving labels. If the graph
must accept both labels during the move, declare both first. Retire the old
type only after all affected nodes and relationships satisfy the new rules.

### Give up a declaration

Apply `database.Schema(_ => { })` once to drop the owned node types, edge
types and indexes. Resolve any rule that prevents those drops. Named
constraints remain. Simply omitting the `Schema` call stops the comparison
and leaves definitions and ownership intact.
