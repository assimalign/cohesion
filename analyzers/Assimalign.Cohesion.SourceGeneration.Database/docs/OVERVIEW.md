# Assimalign.Cohesion.SourceGeneration.Database

The generator gives each query file in a Database SDK project a C# string
constant. A project can use all three languages with any database model.

| File | Constant |
| --- | --- |
| `Seed/Countries.csql` | `SqlFiles.Seed.Countries` |
| `Queries/FindUser.coql` | `OqlFiles.Queries.FindUser` |
| `Queries/FindUser.cgql` | `GqlFiles.Queries.FindUser` |

For example, pass the SQL text to `Script` when the separate schema compiler
is off (`CohesionDatabaseProject=false`, the default).

```csharp
database.Script("seed", SqlFiles.Seed.Countries);
```

The `App.Database` reference pack supplies the generator. The Database SDK selects
the files and checks their syntax. No extra package or project entry is needed.
The SDK's [query files guide](../../../sdks/Assimalign.Cohesion.Sdk.Database/Tasks/docs/OVERVIEW.md#query-files)
covers naming, exclusions and the limits of the separate C# schema compiler.

Each language with files gets an internal static partial class in the global
namespace. Each folder adds a nested class. A wrong name gives a C# compiler
error. Within one language, two constants or a constant and a folder can
compete for one name. The generator reports `COHDB0001` with both paths.
Rename one file or change its `Link`. The file's own extension sets the language.

See [DESIGN.md](DESIGN.md) for the input metadata and how conflicts are resolved.
