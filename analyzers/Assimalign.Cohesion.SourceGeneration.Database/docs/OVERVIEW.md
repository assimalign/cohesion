# Assimalign.Cohesion.SourceGeneration.Database

The generator gives each `.csql` file in a Database SDK project a C# name.
With the `Sql` model, add `Seed/Countries.csql` to the project folder.
You can pass its text to `Script` when the separate schema compiler is off
(`CohesionDatabaseProject=false`, the default).

```csharp
database.Script("seed", SqlFiles.Seed.Countries);
```

The `App.Database` reference pack supplies the generator. The Database SDK selects
the files and checks their SQL syntax. No extra package or project entry is needed.
The SDK's [SQL files guide](../../../sdks/Assimalign.Cohesion.Sdk.Database/Tasks/docs/OVERVIEW.md#sql-files)
covers naming, exclusions and the limits of the separate C# schema compiler.

`SqlFiles` is an internal static partial class in the global namespace. Each folder
adds a nested class. A wrong name gives a C# compiler error. If two files need the
same constant, or a constant and a folder need the same name, the generator reports
`COHDB0001` with both paths. Rename one of them or change its `Link`.

See [DESIGN.md](DESIGN.md) for the input metadata and how conflicts are resolved.
