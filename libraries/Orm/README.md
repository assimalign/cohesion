# Orm

The Orm area maps an application's entity classes to a Cohesion database: where each entity is stored,
under which names, and how its relationships are kept. Every database has its own model builder, with
its own verbs and conventions. All of them derive from one builder in the area root and give the
application the same neutral model of its classes. An entity is a `partial` class marked `[OrmEntity]`, or a
class that a source generator writes from a model. The generator describes every entity while the application
compiles.

**The area is temporary.** A database package here references a client under `resources/Database/`,
which a library may not do. COHLIB001 lets exactly these four projects through until the ORM has a
permanent home (decided 2026-12-22). Until then nothing here is packed or released.

## Project map

An arrow means "references": every database package references the area root and the client of its own
database.

```mermaid
flowchart LR
    OrmSql["Orm.Sql"] --> Root["Orm (area root)"]
    OrmGraph["Orm.Graph"] --> Root
    OrmDocuments["Orm.Documents"] --> Root
    OrmKeyValue["Orm.KeyValuePair"] --> Root
    OrmSql --> SqlClient["Database.Sql.Client"]
    OrmGraph --> GraphClient["Database.Graph.Client"]
    OrmDocuments --> DocumentsClient["Database.Documents.Client"]
    OrmKeyValue --> KeyValueClient["Database.KeyValuePair.Client"]
```

No database package references another, and the root references nothing but the BCL at run time. The root
carries the source generator,
[`Assimalign.Cohesion.SourceGeneration.Orm`](../../analyzers/Assimalign.Cohesion.SourceGeneration.Orm/), as
an analyzer.

| Project | Holds | An entity becomes | A relationship becomes |
| --- | --- | --- | --- |
| [`Assimalign.Cohesion.Orm`](./Assimalign.Cohesion.Orm/) | `[OrmEntity]`, the neutral model `IOrmModel`, the base of every model builder, and the contracts `IOrmContext`, `IOrmEntitySet<T>` and `IOrmQuery<T>` | | |
| [`Assimalign.Cohesion.Orm.Sql`](./Assimalign.Cohesion.Orm.Sql/) | `SqlModelBuilder` | a table, or several | a foreign key, or a join table |
| [`Assimalign.Cohesion.Orm.Graph`](./Assimalign.Cohesion.Orm.Graph/) | `GraphModelBuilder` | a node, or an edge that carries data | an edge |
| [`Assimalign.Cohesion.Orm.Documents`](./Assimalign.Cohesion.Orm.Documents/) | `DocumentModelBuilder` | a collection | a field with the key of the related document |
| [`Assimalign.Cohesion.Orm.KeyValuePair`](./Assimalign.Cohesion.Orm.KeyValuePair/) | `KeyValueModelBuilder` | an entry | a key under the key of the parent |

The Blob and Cache databases have no package here, because neither stores entities.

## The model is not the schema

A database has two declarations, on purpose (decided 2026-12-22):

- **The schema ships with the database project**, as a `.dacpac` does for SQL Server. A SQL schema is
  declared with `SqlSchemaBuilder` from `Assimalign.Cohesion.Database.Sql.Schema`.
- **The model belongs to the client.** It says how the classes of one application map onto that
  database, and it does not have to match it one to one: a value object spreads over columns, several
  classes can share a table, and one class can use several tables.

A model never creates or changes a database.

## Layering

The root is L1: it needs no database and no other Cohesion library. The four database packages reach
into L3, which is the exception described above and the reason the area moves later. The rule and its
exception are in [`build-system.md`](../../.claude/rules/build-system.md), "The temporary ORM
exception".

`.github/workflows/library-orm.yml` builds and tests the area, and it publishes and runs the area's
NativeAOT guard. The full reference graph of the repository is in
[docs/DEPENDENCIES.md](../../docs/DEPENDENCIES.md).

## Status

The model builders and the source generator are done and tested, and an application that uses them can be
compiled ahead of time. Nothing reads or writes a database yet: the context, the sets and the queries are
interfaces that no package implements. The list of what is missing is in the root's
[DESIGN.md](./Assimalign.Cohesion.Orm/docs/DESIGN.md), "Not here yet".

| Project | Documents |
| --- | --- |
| `Assimalign.Cohesion.Orm` | [OVERVIEW.md](./Assimalign.Cohesion.Orm/docs/OVERVIEW.md), [DESIGN.md](./Assimalign.Cohesion.Orm/docs/DESIGN.md) |
| `Assimalign.Cohesion.Orm.Sql` | [OVERVIEW.md](./Assimalign.Cohesion.Orm.Sql/docs/OVERVIEW.md), [DESIGN.md](./Assimalign.Cohesion.Orm.Sql/docs/DESIGN.md) |
| `Assimalign.Cohesion.Orm.Graph` | [OVERVIEW.md](./Assimalign.Cohesion.Orm.Graph/docs/OVERVIEW.md), [DESIGN.md](./Assimalign.Cohesion.Orm.Graph/docs/DESIGN.md) |
| `Assimalign.Cohesion.Orm.Documents` | [OVERVIEW.md](./Assimalign.Cohesion.Orm.Documents/docs/OVERVIEW.md), [DESIGN.md](./Assimalign.Cohesion.Orm.Documents/docs/DESIGN.md) |
| `Assimalign.Cohesion.Orm.KeyValuePair` | [OVERVIEW.md](./Assimalign.Cohesion.Orm.KeyValuePair/docs/OVERVIEW.md), [DESIGN.md](./Assimalign.Cohesion.Orm.KeyValuePair/docs/DESIGN.md) |
| `Assimalign.Cohesion.SourceGeneration.Orm` | [OVERVIEW.md](../../analyzers/Assimalign.Cohesion.SourceGeneration.Orm/docs/OVERVIEW.md), [DESIGN.md](../../analyzers/Assimalign.Cohesion.SourceGeneration.Orm/docs/DESIGN.md) |
