# Assimalign.Cohesion.Database.Graph.Schema

`GraphSchema.Create` takes a database name and a callback that declares the
graph by name. The result contains the database name and an ordered, read-only
list of GQL commands. It needs no running engine.

## Declare and run a schema

Use [Graph.Schema.Migrations](../../Assimalign.Cohesion.Database.Graph.Schema.Migrations/docs/OVERVIEW.md)
to apply the declaration at startup. To run it by hand in an empty database,
execute each command once in order. This example creates both element types in
one statement, then creates two indexes.

```csharp
using System.Threading;

using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Graph.Schema;

var people = GraphSchema.Create("people", schema =>
{
    schema.Node("Person", node =>
    {
        node.Property("Name").StringType().NotNull();
        node.Property("Email").StringType();
        node.Index("Person_Email").Exact("Email");
        node.Index("Person_Search").FullText("Name", "Email");
    });
    schema.Edge("KNOWS", "Person", "Person", edge => edge.Property("Since").Int32Type());
});

await using var engine = GraphDatabaseEngine.Create("local", new());
var database = await engine.CreateDatabaseAsync(people.Name, CancellationToken.None);
await using var session = await database.CreateSessionAsync(CancellationToken.None);
foreach (var statement in people.Statements)
{
    await session.ExecuteAsync(statement.ToString(), cancellationToken: CancellationToken.None);
}
```

The statements have no `IF NOT EXISTS`. A second run fails at the first
statement. An empty declaration has no commands.

## Choose properties

Names are case-sensitive. An edge names its relationship type, source label and
target label. Both labels must identify nodes in this declaration, even if they
come later. For an edge without properties, use `schema.Edge("KNOWS", "Person", "Person")`.

Declare each property once on its node or edge and choose one type. A property
permits null unless you call `NotNull()`. In the example, a Person needs a Name
and can omit Email. A KNOWS edge can omit Since.

| Property method | GQL type |
|---|---|
| `BooleanType()` | `BOOLEAN` |
| `Int8Type()` | `INT8` |
| `Int16Type()` | `INT16` |
| `Int32Type()` | `INT32` |
| `Int64Type()` | `INT64` |
| `Float32Type()` | `FLOAT32` |
| `Float64Type()` | `FLOAT64` |
| `DecimalType()` | `DECIMAL` |
| `StringType()` | `STRING` |
| `PointType()` | `POINT` |
| `VectorType()` | `VECTOR` |

## Use an index by name

Give each index a name unique across all nodes and edges. Use that name in
queries and when comparing indexes at startup. An index refers to properties
declared on the same element. The properties can appear later in its callback.
The engine permits one exact index and one text index per label and property.

| Example | Where | Property types |
|---|---|---|
| `node.Index("by_email").Exact("Email")` | Nodes | Boolean, numeric or string |
| `node.Index("contains").Text("Name")` | Nodes | String |
| `node.Index("people").FullText("Name", "Email")` | Nodes and edges | One or more strings |
| `edge.Index("places").Point("Location")` | Nodes and edges | Point |
| `edge.Index("similar").Vector("Embedding", 3)` | Nodes and edges | Vector |

`FullText("Name", "Email")` searches two fields with the default `simple` analyzer.
To choose an analyzer, pass the property names as an array, as in
`FullText("english", ["Name", "Email"])`. Field order matters.
A vector index takes a dimension and defaults to `GraphVectorSimilarity.Cosine`.
Pass `GraphVectorSimilarity.Euclidean` for Euclidean distance. The engine
chooses the extent of a point index.

## Errors

An invalid argument throws at the call. This includes null arguments, blank
names, an empty full-text list, a repeated property in that list, a dimension
below one or an undefined similarity.

`Create` reports declaration errors together in one `GraphSchemaException`.
Each error has a `CG03101` diagnostic in declaration order.

- A node label, relationship type or index name occurs twice.
- An edge names an undeclared source or target node.
- A property is declared twice on one element or has zero or multiple types.
- An index has zero or multiple kinds.
- An index refers to an undeclared property or a type the index cannot use.

The database checks name lengths, analyzer availability and the maximum vector
dimension when it runs the commands. The [design](DESIGN.md) lists the
definitions that need GQL.
