# Assimalign.Cohesion.SourceGeneration.Database design

## Inputs and delivery

The Database SDK passes each `CohesionQueryFile` to Roslyn as an additional file.
`CohesionQueryFilePath` gives its logical path in the project, including any `Link`.
The SDK replaces `#` and `;` with `_` in this metadata because either character
starts a comment in an editorconfig value. The physical path stays intact.
`QueryFileGenerator` ignores files without that metadata. It reads the text
from Roslyn so an editor can supply unsaved changes.

The physical extension selects the language regardless of case. The generator
collects files separately for SQL (`.csql`), OQL (`.coql`) and GQL (`.cgql`).
It emits one source per language present in the project. Editing a query leaves
the other languages cached. The generator reads no C# symbols, so a C# edit
alone leaves all three outputs cached.

This diagram shows the inputs that the generated source depends on.

```mermaid
flowchart LR
    Sql["SqlFiles.g.cs"] --> Generator["QueryFileGenerator"]
    Oql["OqlFiles.g.cs"] --> Generator
    Gql["GqlFiles.g.cs"] --> Generator
    Generator --> Files["AdditionalFiles"]
    Generator --> Path["CohesionQueryFilePath metadata"]
```

The generator targets `netstandard2.0` and uses Roslyn. The `App.Database`
reference pack carries it under `analyzers/dotnet/cs`. The separate
[Database SDK task](../../../sdks/Assimalign.Cohesion.Sdk.Database/Tasks/docs/DESIGN.md)
checks syntax before compilation. This keeps the query parsers out of the compiler.

## Names and conflicts

The generator treats both slash styles alike. Within each language it sorts
by logical path and then by physical path using ordinal comparisons. It removes the last extension
and converts each segment to a C# identifier using Roslyn's character and keyword
rules. Contextual keywords get `@` too. For example, declaring a class named
`file` without the prefix would give CS9056. Applying the same rule to both files
and folders keeps the collision check consistent. A member with its enclosing
type's name gets a trailing underscore to avoid CS0542. The generated file
allows names such as `Equals` to hide members of `object` and preserves lowercase
folder names such as `changes` without a warning.

At each level, folders with the same identifier share a nested class. If a
constant would have the same name, the folder wins so its contents remain
available. If files compete for one constant, the first file in sorted order
keeps it. `COHDB0001` points at each rejected file and names both paths.
When two links are identical it gives the physical paths.

## Text

Each constant contains the entire file. CRLF and lone CR become LF so the
SQL engine sees the same script hash across checkouts. Roslyn quotes the result as
a C# string literal. The program can use it without reading a file, looking up
a resource or loading the generator.
