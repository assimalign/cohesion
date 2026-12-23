# Assimalign.Cohesion.Database.Graph.Schema

Declare a graph in C# and use its GQL statements to create the schema in an
empty database. `GraphSchema.Create` needs no running engine. Its result has
a database name and a read-only list of commands. Each command's `ToString()`
returns one complete statement.

## Declare and run a schema

Use [Graph.Schema.Migrations](../../Assimalign.Cohesion.Database.Graph.Schema.Migrations/docs/OVERVIEW.md) to apply the declaration each time the engine starts.

This example uses the [Graph engine](../../Assimalign.Cohesion.Database.Graph/docs/OVERVIEW.md)
to run the statements by hand. It adds the `Person` node type and the `KNOWS`
edge type together, then creates the `Person_Email` index.

```csharp
using System.Threading;

using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Graph.Schema;

var people = GraphSchema.Create("people", schema =>
{
    schema.Node<Person>("Person", node =>
    {
        node.Required(person => person.Name);
        node.Property(person => person.Email);
        node.Index(person => person.Email);
    });
    schema.Edge<Knows>("KNOWS", "Person", "Person", edge =>
    {
        edge.Property(knows => knows.Since);
    });
});

await using var engine = GraphDatabaseEngine.Create("local", new());
var database = await engine.CreateDatabaseAsync(people.Name, CancellationToken.None);
await using var session = await database.CreateSessionAsync(CancellationToken.None);
foreach (var statement in people.Statements)
{
    await session.ExecuteAsync(statement.ToString(), cancellationToken: CancellationToken.None);
}

sealed record Person(string Name, string? Email);
sealed record Knows(int Since);
```

Run the commands once, in order. None has `IF NOT EXISTS`, so a second run
fails at the first one. An empty declaration has no commands.

An edge may name node labels that the callback declares later. For an edge
without properties use the `Edge` overload with three names.

## Choose properties

Select a field or property directly on the parameter. Its name and case carry
over to GQL. The first mention declares the property, even in an index. Repeated
mentions share one declaration. The same C# type can supply different selections
for different labels.

| C# member type | GQL property type |
|---|---|
| `bool` | `BOOLEAN` |
| `sbyte` | `INT8` |
| `byte`, `short` | `INT16` |
| `ushort`, `int` | `INT32` |
| `uint`, `long` | `INT64` |
| `ulong`, `decimal` | `DECIMAL` |
| `float` | `FLOAT32` |
| `double` | `FLOAT64` |
| `string` | `STRING` |
| `DatabaseVector` | `VECTOR` |
| `GraphPoint` | `POINT` |
| Enum | The mapping for its underlying integer type |

A non-nullable value type declares `NOT NULL`. A nullable value type uses
the same GQL type and permits null. All reference types permit null, including
`string` without a nullable annotation. `Required` makes the property `NOT NULL`
regardless of when it appears.

## Use an index by name

The name starts with the label or relationship type. Full-text and vector
queries use the generated name.

| Call | Applies to | Example index name |
|---|---|---|
| `Index` | Nodes | `Person_Email` |
| `TextIndex` | Nodes | `Person_Email_Text` |
| `FullTextIndex` | Nodes and edges | `Article_Title_Body_FullText` |
| `PointIndex` | Nodes and edges | `Place_Location_Point` |
| `VectorIndex` | Nodes and edges | `Article_Embedding_Vector` |

A full-text index includes every selected property name in order. Its default
analyzer is `simple`. A vector index specifies a dimension and uses `cosine`
unless you choose `GraphVectorSimilarity.Euclidean`. A point index leaves the
extent to the engine.

## Errors

A bad argument throws an argument exception at the call: null, a blank name,
a selector that is not a member of its parameter, an empty or repeated full-text
selection, a dimension below one or an undefined similarity.

`Create` collects the errors of the declaration and throws them together as one
`GraphSchemaException`. Each is a diagnostic with the code `CG03101`, in the
order of declaration:

- a node label or relationship type declared twice
- an edge whose source or target is not a declared node
- a member whose type is not in the table, such as a character, a date, a GUID,
  a byte array, a collection or a class
- two indexes with the same name. The parts of a name are joined with `_`, so
  property `A_B` of label `P` and property `B` of label `P_A` both give `P_A_B`

The database checks the length of a name, the analyzer and the largest dimension
when a statement runs. The [design](DESIGN.md) lists the parts of a graph schema
that only GQL can express.
