# Orm

The Orm area is the shared base of the Cohesion ORM, which maps the entity classes of an application to a
Cohesion database. The base knows no database: it describes entities and relationships, checks what an
application declares, and defines how data is read and saved. What an entity becomes, and what a relationship
becomes, belongs to a package for each database. Those packages live beside their clients in
[`resources/Database/`](../../resources/Database/README.md).

An entity is a `partial` class marked `[OrmEntity]`, or a class that a source generator writes from a model. The
generator describes every entity while the application compiles.

## Project map

An arrow means "references": every database package references the base and the client of its own database.

```mermaid
flowchart LR
    SqlOrm["Database.Sql.Orm"] --> Root["Orm (area root)"]
    GraphOrm["Database.Graph.Orm"] --> Root
    DocumentsOrm["Database.Documents.Orm"] --> Root
    KeyValueOrm["Database.KeyValuePair.Orm"] --> Root
    SqlOrm --> SqlClient["Database.Sql.Client"]
    GraphOrm --> GraphClient["Database.Graph.Client"]
    DocumentsOrm --> DocumentsClient["Database.Documents.Client"]
    KeyValueOrm --> KeyValueClient["Database.KeyValuePair.Client"]
```

No database package references another, and the root references nothing but the BCL at run time. The root
carries the source generator,
[`Assimalign.Cohesion.SourceGeneration.Orm`](../../analyzers/Assimalign.Cohesion.SourceGeneration.Orm/), as
an analyzer.

| Project | Holds | An entity becomes | A relationship becomes |
| --- | --- | --- | --- |
| [`Assimalign.Cohesion.Orm`](./Assimalign.Cohesion.Orm/) | `[OrmEntity]`, `IOrmModel` with its application layer and its data layer, the base classes of every model builder and context, and the contracts `IOrmContext` and `IOrmEntitySet<T>` with its forms for LINQ and `Include` | | |
| [`Assimalign.Cohesion.Database.Sql.Orm`](../../resources/Database/Assimalign.Cohesion.Database.Sql.Orm/) | `SqlModelBuilder` and `SqlOrmModel`, and `SqlOrmContext`, which reads and saves | a table, or several | a foreign key, or a join table |
| [`Assimalign.Cohesion.Database.Graph.Orm`](../../resources/Database/Assimalign.Cohesion.Database.Graph.Orm/) | `GraphModelBuilder` and `GraphOrmModel`, and `GraphOrmContext`, which reads and saves | a node, or an edge that carries data | an edge |
| [`Assimalign.Cohesion.Database.Documents.Orm`](../../resources/Database/Assimalign.Cohesion.Database.Documents.Orm/) | `DocumentModelBuilder` and `DocumentOrmModel`, and `DocumentOrmContext`, which reads and saves | a collection | a field with the id of the related document |
| [`Assimalign.Cohesion.Database.KeyValuePair.Orm`](../../resources/Database/Assimalign.Cohesion.Database.KeyValuePair.Orm/) | `KeyValueModelBuilder` and `KeyValueOrmModel`, and `KeyValueOrmContext`, which reads and saves | an entry | a key under the key of the parent |

The Blob and Cache databases have no package, because neither stores entities.

## The model is not the schema

A database has two declarations, on purpose (decided 2026-12-22):

- **The schema ships with the database project**, as a `.dacpac` does for SQL Server. A SQL schema is
  declared with `SqlSchemaBuilder` from `Assimalign.Cohesion.Database.Sql.Schema`.
- **The model belongs to the client.** It says how the classes of one application map onto that
  database, and it does not have to match it one to one: a value object spreads over columns, two classes
  can be the halves of one row, and one class can use several tables.

A model never creates or changes a database.

## Layering

The root is L1: it needs no database and no other Cohesion library. The database packages are part of L3 and
reference it, never the other way around.

`.github/workflows/library-orm.yml` builds and tests the root, and it publishes and runs the area's
NativeAOT guard. `resource-database.yml` builds and tests the database packages, also when the root changes. The
full reference graph of the repository is in [docs/DEPENDENCIES.md](../../docs/DEPENDENCIES.md).

## Status

All four databases have a model builder and a context that reads and saves. Key-Value has no queries, so its context
finds entities by their keys. An application that uses the family can be compiled ahead of time. What is missing is in
the "Not here yet" list of each `DESIGN.md`.

Every project is a NuGet package. An application references the package of its database, and the base comes along with
its generator. No shared framework contains them, because only the program that uses a database needs one.

| Project | Documents |
| --- | --- |
| `Assimalign.Cohesion.Orm` | [OVERVIEW.md](./Assimalign.Cohesion.Orm/docs/OVERVIEW.md), [DESIGN.md](./Assimalign.Cohesion.Orm/docs/DESIGN.md) |
| `Assimalign.Cohesion.SourceGeneration.Orm` | [OVERVIEW.md](../../analyzers/Assimalign.Cohesion.SourceGeneration.Orm/docs/OVERVIEW.md), [DESIGN.md](../../analyzers/Assimalign.Cohesion.SourceGeneration.Orm/docs/DESIGN.md) |
