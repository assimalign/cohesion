# Cohesion Build Tasks Design

## Design intent

`Assimalign.Cohesion.Build.Tasks` supplies MSBuild tasks used by the repository's shared targets.
It targets `netstandard2.0` to load in process under both Visual Studio's .NET Framework MSBuild
and command-line Core MSBuild. Generated application code remains compatible with NativeAOT.

## Value-type generation

`CodeGenerationCreateValueTypeTask` handles `CohesionValueType` in the repository.
The base SDK's `CreateValueTypesTask` handles `ValueType`. Each task supplies the item name
for diagnostics and the header, the task name for the header and whether to allow `Ulid`.
Only the repository item allows `Ulid` because `Assimalign.Cohesion.Core` defines it.

Both assemblies compile the internal generator and its formatting helper from
`build/Tasks/shared/ValueTypes/`. The SDK links those files with `Compile`. This keeps the
repository task in process on both MSBuild runtimes and the SDK task on `net11.0` without
adding a package dependency. The two targets depend on the same source through their tasks.

```mermaid
flowchart LR
    Targets["Build.CodeGeneration.targets"] --> Task["CodeGenerationCreateValueTypeTask"]
    Sdk["SDK ValueType.targets"] --> SdkTask["CreateValueTypesTask"]
    Task --> Generator["ValueTypeGenerator"]
    SdkTask --> Generator
```

The generator checks all metadata before writing files or deleting orphans. It resolves each
`Include` against the project directory and each generated path against the output directory.
It includes the trailing separator in each directory check to exclude siblings with a common
prefix. A rooted `Include` or a path outside either directory reports `COHVT007`.
Each output item carries `Name`, `FilePath` and `RelativePath`.

Both targets pass all items before `CoreCompile`. An `Inputs`/`Outputs` check could pass only
changed items, so cleanup would delete other items' sources. The generator removes orphaned
`*.generated.cs` files under its own directory and writes CRLF sources only when content
changes. Unchanged timestamps keep compilation incremental.

`HasCustomToString="true"` suppresses the parameterless `ToString()` override and
`DebuggerDisplay` together. A checked-in partial supplies both, allowing credential values to
redact diagnostic display without replacing construction, validation, equality or JSON. One
option keeps the two diagnostic surfaces coordinated. It defaults to false and uses the existing
boolean parser and `COHVT005` diagnostic. Non-string formatted overloads, explicit `Value` access,
and JSON expose the underlying runtime value.

Generated XML documentation names every parameter as declared. A member inherits its docs with
`<inheritdoc/>` only when its parameter names match the BCL contract it implements. Otherwise it
carries explicit tags. That covers the operators (`a`/`b` against `left`/`right`) and the provider
`Parse`/`TryParse` overloads (`value`/`span` against `s`). Two alternatives were rejected. Renaming
the parameters would let `<inheritdoc/>` resolve, but it changes the public metadata of every value
type in the repository. Keeping `<inheritdoc/>` leaves the mismatch invisible, because the
compiler never checks it, while explicit tags fail with CS1572/CS1573 under
`GenerateDocumentationFile`. Exception tags list only what the member can throw or propagate for
its runtime type, so no Ulid formatting or Guid parse overflow is documented.

Core's test assembly owns conformance fixtures and direct task tests. A compiled redacted partial
proves the generator leaves both members to handwritten code without runtime reflection. Direct
generation tests cover struct/class and string/numeric kinds, omitted/false behavior, and invalid
metadata. Documentation tests read every public member of every runtime type, kind, and
validation combination. They require a `<param>` tag for each declared parameter and no stale tag.
They allow `<inheritdoc/>` only on the name-matching contracts, and they pin the exception tags per
runtime type. See the [metadata contract](../../../docs/build/MSBUILD_COHESION_PROPS.md#value-types)
for the complete generated surface.
