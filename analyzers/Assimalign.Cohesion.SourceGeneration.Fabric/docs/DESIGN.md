# Assimalign.Cohesion.SourceGeneration.Fabric Design

## Design intent

An application host adds a program to its model by naming the project that builds it, as a type argument.
The type carries the project's path and assembly name, and the resource type it backs, so the compiler
refuses a project in the wrong section. Nobody writes that type by hand: the project's SDK says what the
project backs (decided 2026-12-08), the host's build reads it from each project it references, and
`ProgramProjectGenerator` writes the type.

```mermaid
flowchart LR
    Sdk["Sdk.Web sets CohesionProgramResourceType"] --> Target["Base SDK target GetCohesionProgramProject"]
    Target --> Collect["Fabric.Programs build step asks every project reference"]
    Collect --> Files["AdditionalFiles with CohesionProgram metadata"]
    Files --> Generator["ProgramProjectGenerator"]
    Generator --> Projects["Projects.g.cs: one type per project"]
```

## The three parts

| Part | Where | Does |
| --- | --- | --- |
| The property | `sdks/Assimalign.Cohesion.Sdk.Web/Targets/Sdk.Web.props` | Sets `CohesionProgramResourceType` to `Assimalign.Cohesion.Fabric.Web.WebResource` unless the project set its own value |
| The target | `sdks/Assimalign.Cohesion.Sdk/Targets/Assimalign.Cohesion.Sdk.ProgramProject.targets` | `GetCohesionProgramProject` returns the project's path with its name, assembly name and resource type. It returns nothing while the property is empty, and it builds nothing |
| The build step | `fabric/Programs/Assimalign.Cohesion.Fabric.Programs/buildTransitive/Assimalign.Cohesion.Fabric.Programs.targets` | `CohesionCollectProgramProjects` calls the target on every project reference and adds each answer to `AdditionalFiles`, with the path relative to the referencing project |

The base SDK sets no default for the property, so a project built with the base SDK alone gets no project
type. Which SDK marks a project as a plain workload is not decided.

The build step runs before the compiler's editor config file is generated, because that file is how item
metadata reaches a generator. It asks each reference with the properties that reference's own build gets,
so no project is evaluated a second way. A reference without the target is skipped.

## What the generator reads

The generator reads four values of each additional file, and never the file itself:

| Metadata | Used for | When empty |
| --- | --- | --- |
| `CohesionProgramResourceType` | The type argument of `IProgramProject<TResource>`, as a metadata name | The file is not a program project and is ignored |
| `CohesionProgramName` | The project type's name | The file's name without its extension |
| `CohesionProgramPath` | `Path` | The file's name |
| `CohesionProgramAssemblyName` | `AssemblyName` | The member is not generated, so the contract's default (`null`) stands |

It generates nothing in a compilation that has no `Assimalign.Cohesion.Fabric.IProgramProject<TResource>`,
because nothing there can use a project type.

Projects are ordered by name, then by file, so the source does not depend on the order the build hands
them over in. The path uses forward slashes and is relative to the referencing project, so the source is
the same on every machine.

`Projects.Programs` maps the generated project paths to `ProgramBridge.RunTierAsync` method groups.
The generator checks the compiler's assembly references for a public bridge with that signature.
A project reference that supplies metadata alone still gets its project type. Its path has no
entry in the map.

## The generated image runner

When the compilation can see both `IApplicationRunner` and `ProgramImages`, a separate
`Projects.Images.g.cs` adds `Projects.WithImages(inner, images)` with optional `ProgramImages` options.
Its private runner awaits `ProgramImages.ApplyAsync`
before forwarding the resulting model. `ProgramImages` owns file reading, the default child build, and
copying program resources to apply images. COHFAB002 keeps `Fabric.Programs` independent of the application
contracts, so the runner is emitted where both are available.

The Programs package exposes the AppHost project path as the compiler-visible property
`CohesionAppHostProjectFile`. Only the image-runner source uses the machine-specific value. It supplies
the project path when both `ImagesFile` and `ProjectFile` are null. The generated method uses a record copy
to fill that path while preserving the caller's options.

## Refusals

- **`COHFAB105`, a warning.** The named resource type is not in the compilation, is generic, is not
  accessible from the project, or does not implement `IResource`. The usual cause is a host that references
  a Web project without the package that holds the Web resource. The other projects still get their types.
- **`COHFAB106`, an error.** Two projects give one type name, for example `My.App` and `My_App`. The first
  by name keeps the type. A build with two indistinguishable project types must not pass.

Both are reported on the referenced project's file.

## The type's name

Every character an identifier cannot hold becomes an underscore. A name that does not start with a letter
or underscore gets a leading underscore, and a C# keyword gets `@`. The reserved names `Projects`,
`Programs` and `WithImages` get a trailing underscore.

## Delivery and tests

The generator inherits `netstandard2.0` from `analyzers/Directory.Build.props` and references Roslyn only.
It has no package of its own: `Assimalign.Cohesion.Fabric.Programs` carries it under `analyzers/dotnet/cs`
together with the build step under `buildTransitive`, so a host that references the package needs nothing
else. No SDK framework carries the fabric authoring surface yet.

`Assimalign.Cohesion.SourceGeneration.Fabric.Tests` runs the generator against a minimal source model of
the fabric contracts, with in-memory additional files. `Assimalign.Cohesion.Fabric.Web.Tests` checks the
whole path: it references a fixture project that imports the SDK's own property and target files, and
reads the generated type.

## Not covered

- A project built from the packed `Assimalign.Cohesion.Sdk.Web` package is not exercised here. The fixture
  imports the two SDK files by path. The SDK consumer smoke is where that check belongs.
- The four diagnostics this project reported before, `COHFAB101` to `COHFAB104`, are removed. They checked
  spellings of an authoring surface that no longer exists, and they never shipped.
