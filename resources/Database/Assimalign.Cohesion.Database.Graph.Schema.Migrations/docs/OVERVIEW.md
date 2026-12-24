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

A named `Script(name, gql)` runs once. A callback runs at every start. Both
share the same registration order. At its turn, `Schema` reads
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
The database must exist. A pending named script stops the build with its name.
A pending declaration stops it with the number of statements and the first one.
Verify runs none of them.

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

Put a named script before `Schema`. The script fills the missing values once.
The declaration then checks the stored nodes. Use each example in place of
the `graph.AddDatabase` call above. Use these records after the top-level statements.

```csharp
sealed record Person(string? Name);
sealed record Place(string Name);
sealed record Resident(long Age);
```

```csharp
graph.AddDatabase("people", database =>
{
    database.Script("fill-names", "MATCH (n:Person) WHERE n.Name IS NULL SET n.Name = 'unknown'");
    database.Schema(schema => schema.Node<Person>("Person", node => node.Required(person => person.Name)));
});
```

One script is one GQL statement. Its name and text digest commit with the data.
A failed script leaves no record. Correct it and retry under the same name.
After it commits, give a different statement a new name. A new database runs
every named script on an empty graph too. Use `DROP INDEX prices IF EXISTS`
when an index might be absent.

A script must fit in `graph.Options.QueryMemoryBudget`. The default is 256 MiB.
A repair that exceeds the limit fails with CG05020 and changes nothing. Raise
the option for that start. The required memory depends on the data and the query.

### Rename a label

Suppose a VISITS edge goes from Person to Place. Its rule would reject the
change to Town. Release the graph type, move the label on each node, then
declare the new endpoint. The nodes and their relationships keep their identities.
The C# record `Place` has the label `Town`.

```csharp
graph.AddDatabase("people", database =>
{
    database.Script("release-place", "ALTER CURRENT GRAPH TYPE SET {}");
    database.Script("rename-place", "MATCH (n:Place) SET n:Town REMOVE n:Place");
    database.Schema(schema =>
    {
        schema.Node<Person>("Person", node => node.Required(person => person.Name));
        schema.Node<Place>("Town", node => node.Required(place => place.Name));
        schema.Edge("VISITS", "Person", "Town");
    });
});
```

**Cost of `SET {}`.** It clears every rule in the current graph type, including
ad hoc rules that the declaration will not put back. The declaration checks
the whole graph when it installs its rules. Named constraints remain in force.
Each step commits separately. If a later step fails, the earlier steps stand.
The empty type also works on a fresh database, where dropping a specific
missing type would fail.

### Change a property's type

For a change from STRING to INT64, release the type before casting Age.
The declaration uses a `Resident` record with a `long Age` property, so every
Person needs an Age that converts. The cost of `SET {}` applies here too.

```csharp
graph.AddDatabase("people", database =>
{
    database.Script("release-age", "ALTER CURRENT GRAPH TYPE SET {}");
    database.Script("convert-age", "MATCH (n:Person) SET n.Age = CAST(n.Age AS INT64)");
    database.Schema(schema => schema.Node<Resident>("Person", node => node.Property(person => person.Age)));
});
```

### Repair a CLOSED graph

Open the graph before the repair and close it after `Schema`. Closing validates
the resulting graph. Use a separate name for each step. If a repair fails
after OPEN commits, the graph stays open until the close step succeeds.

For missing names, keep the graph type in place.

```csharp
graph.AddDatabase("people", database =>
{
    database.Script("open-names", "ALTER CURRENT GRAPH TYPE OPEN");
    database.Script("fill-names", "MATCH (n:Person) WHERE n.Name IS NULL SET n.Name = 'unknown'");
    database.Schema(schema => schema.Node<Person>("Person", node => node.Required(person => person.Name)));
    database.Script("close-names", "ALTER CURRENT GRAPH TYPE CLOSED");
});
```

For a rename, release the graph type while the graph is open. As above,
`SET {}` also clears ad hoc rules.

```csharp
graph.AddDatabase("people", database =>
{
    database.Script("open-places", "ALTER CURRENT GRAPH TYPE OPEN");
    database.Script("release-place", "ALTER CURRENT GRAPH TYPE SET {}");
    database.Script("rename-place", "MATCH (n:Place) SET n:Town REMOVE n:Place");
    database.Schema(schema =>
    {
        schema.Node<Person>("Person", node => node.Required(person => person.Name));
        schema.Node<Place>("Town", node => node.Required(place => place.Name));
        schema.Edge("VISITS", "Person", "Town");
    });
    database.Script("close-places", "ALTER CURRENT GRAPH TYPE CLOSED");
});
```

### Give up a declaration

Apply `database.Schema(_ => { })` once to drop the owned node types, edge
types and indexes. Resolve any rule that prevents those drops. Named
constraints remain. Simply omitting the `Schema` call stops the comparison
and leaves definitions and ownership intact.
