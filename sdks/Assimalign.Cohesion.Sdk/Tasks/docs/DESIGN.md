# Assimalign.Cohesion.Sdk Design

## Design intent

The base SDK is the Cohesion equivalent of `Microsoft.NET.Sdk`: a general build
foundation for plain libraries and executables. It owns defaults, framework
registrations, strongly typed settings, value types, name-only project references, and pin
validation.

The Web SDK illustrates how each area SDK imports the base SDK.

```mermaid
flowchart LR
    Area["Assimalign.Cohesion.Sdk.Web"] --> Base["Assimalign.Cohesion.Sdk"]
    Base --> DotNet["Microsoft.NET.Sdk"]
```

Each area SDK imports the base props and targets before its own `Targets/` files.

## Project defaults and evaluation

`Targets/Assimalign.Cohesion.Sdk.Defaults.props` is imported before
`Microsoft.NET.Sdk` props. A direct base-SDK consumer therefore receives the
Microsoft default `OutputType=Library`. Each resource-area SDK sets the private
`_CohesionResourceSdk` marker before importing the base props, which lets that
same file set `OutputType=Exe` before Microsoft defaults it; a consumer assignment
in the project body still wins. Target-framework, language, nullable, implicit-
using, and AOT defaults remain general base-SDK policy.

`Sdk/Sdk.targets` sets `DisableTransitiveFrameworkReferenceDownloads` when empty.
It defaults resource executables to self-contained for the host runtime identifier
because the App frameworks ship only as runtime packs. It then imports these targets in order.

1. `Microsoft.NET.Sdk/Sdk.targets`
2. Pin validation and framework extension filtering
3. Strongly typed settings, then `Targets/Assimalign.Cohesion.Sdk.ValueType.targets`
4. Name-only project references, program projects and program images

## Strongly typed settings contract

`CohesionAppConfigClass` is the sole opt-in and supplies the generated root
class name. `CohesionAppConfigNamespace` overrides the default
`RootNamespace`. Without the class property, the target collects no inputs and
adds no generated source.

The target collects `appconfig*.json` files from the project directory, matching
the files the Web and Database hosts read.

The generator merges `appconfig*.json` in ordinal-ignore-case path order. A root `$schema`
property is skipped: it points an editor at the file's JSON schema (`assets/schemas/README.md`), it
is not a setting, and as a property name it would not compile.
Null values do not erase known types, integer/floating-point overlays widen to
`double`, and incompatible shapes fail the build. Generated binding uses
explicit `IConfiguration.GetEntry` calls; it does not use reflection, dynamic
activation, or `ConfigurationBinder`. Missing values preserve property
initializers. The target fingerprints the class, namespace, inputs, and task
assembly and places outputs under the target-framework intermediate directory.

## Value types

`CreateValueTypesTask` handles `ValueType` items. The SDK links the generator and formatting
helper from `build/Tasks/shared/ValueTypes/` with `Compile`. The repository's
`CodeGenerationCreateValueTypeTask` compiles the same files for `CohesionValueType`.
The two assemblies share defaults, validation, diagnostics and generated members without
adding a task assembly or a package dependency. The repository task runs in process on
`netstandard2.0`. The SDK registers its `net11.0` task with `Runtime="NET"` so Visual Studio's
.NET Framework MSBuild can use the .NET task host.

Each task passes its item name for diagnostics and the generated header, its task name for
the header and whether it supports `Ulid`. `Assimalign.Cohesion.Core` defines `System.Ulid`.
The base SDK makes no reference to Core, so its `RuntimeType` list excludes `Ulid`.
Validation and the `COHVT001` message use the same ten names.

The generator validates every item before it writes or deletes files. It checks the resolved
`Include` against the project directory and the resolved source path against the output
directory. A trailing separator on each directory keeps similarly named siblings out.
It derives `Name`, `FilePath` and `RelativePath` from `Include`. Each source keeps the item's
relative directory under `$(IntermediateOutputPath)Cohesion\ValueTypes\`. Orphan cleanup
deletes `*.generated.cs` files only there, so settings in the parent directory survive.

Each `ValueType` names a project path to display, while strongly typed settings come from
configuration files and have no source path to show. During evaluation, the SDK sets
`RelativePath` on each item and uses it as the `Link` on the generated `Compile` item.
This preserves the directory from `Include` even though the source lives under `obj`.
The outer build of a multi-targeted project skips these items because it has no
framework-specific output directory.

`_CohesionCreateValueTypes` runs before `CoreCompile` only when `@(ValueType)` has items.
An `Inputs`/`Outputs` check could batch only changed items. Cleanup would mistake unchanged
items for orphans. Passing the complete list also picks up metadata changes. The generator
writes only changed content, so `CoreCompile` stays incremental. Design-time builds pass the
same sources to the compiler. The converter works with a source-generated `JsonSerializerContext`
because the compiler sees the value type as ordinary source.

The target adds every returned file to `FileWrites`. This lets incremental clean remove the
last source when the project drops its last `ValueType`. Design-time builds can leave files
that MSBuild never records. The SDK adds `_CleanCohesionValueTypes` to `CleanDependsOn` to
delete all `*.generated.cs` files under `ValueTypes\`, even when the item list is empty.

Command-line `Clean` leaves those files deleted. Visual Studio does not start a design-time
build after `Clean`. When `BuildingInsideVisualStudio` is `true`,
`_RegenerateCohesionValueTypesAfterClean` restores the current sources for IntelliSense.
In multi-targeted projects, only the inner builds regenerate sources.

## Name-only references

A `ProjectReference` can name a project instead of giving its path. `CohesionProjectReferences`
lists the project files a name can stand for, and
`Targets/Assimalign.Cohesion.Sdk.NameOnly.ProjectReference.targets` replaces each matching name with
the path of the listed project. The metadata on the reference, such as `PrivateAssets`, is kept.

MSBuild compares the whole `Include` with the file names of the listed projects. A path never
equals a file name, so nothing has to decide which form a reference uses, and references written as
paths stay as declared. A name that no listed project has also stays as declared, and the build
reports it with MSB9008. When two listed projects share a file name, the last one in the list wins.

The names resolve during evaluation. The rejected alternative was a custom task that inspects each
reference. A task runs in a target, and static graph restore, graph builds (`-graph`) and Visual
Studio read the evaluated `ProjectReference` items before any target runs. In a trial, both graph
modes failed with MSB4025 because they tried to load the bare name as a project file.

## Program projects

A project that backs a fabric resource names the resource's type in `CohesionProgramResourceType`. The
base SDK sets no default; a resource-area SDK does (`Sdk.Web` names the Web resource).
`Targets/Assimalign.Cohesion.Sdk.ProgramProject.targets` defines `GetCohesionProgramProject`, which a
referencing project calls to learn what it references. It returns the project's full path with
`CohesionProgramName`, `CohesionProgramAssemblyName` and `CohesionProgramResourceType`, and nothing
while the property is empty. It builds nothing. `Assimalign.Cohesion.Fabric.Programs` ships the caller,
and the fabric generator turns each answer into a project type
(`analyzers/Assimalign.Cohesion.SourceGeneration.Fabric/docs/DESIGN.md`).

## Publishing program images

`Targets/Assimalign.Cohesion.Sdk.ProgramImage.targets` defines the explicit
`CohesionPublishProgramImage` target. It restores and publishes the program self-contained for Linux
and calls the .NET SDK's `PublishContainer`. The SDK selects the base image. With the default .NET 11
Linux settings it selects `mcr.microsoft.com/dotnet/runtime-deps:11.0`.

| Property | Effect |
| --- | --- |
| `CohesionProgramImageRegistry` | Registry host with an optional repository prefix. An empty value loads into the local container engine. |
| `CohesionProgramImageRepository` | Repository name, defaulting to the lower-case project name. |
| `CohesionProgramImageArchive` | Output path for a container archive. This destination takes precedence over the registry or local engine. |
| `CohesionProgramImageRuntime` | Linux runtime identifier. The default is `linux-x64`. |
| `CohesionProgramImageConfiguration` | Configuration for the program restore and publish. The default is `Release`. |
| `LocalRegistry` | Optional .NET SDK engine selection, for example `Docker` or `Podman`. With the property empty, .NET 11 tries platform-native tools first. |

The target clears its publish directory before each publish. It returns `repository:<tag>` for a local
load or archive and `registry/repository:<tag>` for a registry push. The tag is the lower-case SHA-256
of an ordered index of the published files. The index records each forward-slash relative path as a
length-prefixed UTF-8 string, then the SHA-256 of that file's bytes. A manifest digest depends on the
SDK's complete image bytes, so it can change even when the program's published files are identical.
The target passes `SOURCE_DATE_EPOCH=0` to the .NET SDK as a fixed image timestamp.
A project without `CohesionProgramResourceType` returns no items and runs no publish.

## SDK pin agreement

The base validation task finds the nearest `global.json`. Every present,
recognized `Assimalign.Cohesion.Sdk*` entry is compared with ordinal string
equality; absence is allowed. The base pin is the anchor when present, otherwise
the first recognized identity in ordinal order is the anchor. This validates
agreement rather than imposing the repository's canonical version, so the local
identity is supported.
## Framework boundary

The base registers every `KnownFrameworkReference` but auto-includes none. It is
a library SDK like `Microsoft.NET.Sdk`; a direct executable names App explicitly.
Each resource-area SDK adds App plus App.<Area> under one
`CohesionAutoIncludeAppFramework` condition. App is the transitive Assimalign project-reference
closure of the hosting-kernel roots in `libraries/App/Assimalign.Cohesion.App.props`, plus its
umbrella assembly. Connections is a kernel root because every area hosting module depends on it.
Other libraries are consumed as ordinary packages.

Since .NET 11, `Microsoft.NETCore.App` itself carries `Microsoft.Extensions.*.Abstractions`,
`Options`, `Primitives` and the Logging and Options source generators.
`Targets/Assimalign.Cohesion.Sdk.FrameworkExtensions.targets` removes them from the compile
references and the analyzers after the targeting pack resolves (owner decision, 2026-12-08: the
partial hide), so a consumer that names one of their types fails with CS0234. The hide is partial
because a shared framework cannot be subset: the assemblies stay in it at run time. Only items whose
`FrameworkReferenceName` is `Microsoft.NETCore.App` are removed, so a package that brings
`Microsoft.Extensions.*` is untouched. `CohesionHideFrameworkExtensions=false` turns it off for a
project. The rejected alternative was to let the types through and rely on review: the editor
would offer `ILogger` and `IServiceCollection` beside Cohesion's own logging and container on every
completion.

## Diagnostics

| Code | Severity | Contract |
| --- | --- | --- |
| COHSDK002 | Error | All present recognized Cohesion SDK pins agree exactly and the pinned .NET SDK is valid and at least `11.0.100`. |
| COHVT001 | Error | `RuntimeType` must be `Int`, `Short`, `Long`, `UInt`, `UShort`, `ULong`, `Double`, `Decimal`, `String` or `Guid`. |
| COHVT002 | Error | `Namespace` must have a nonblank value. |
| COHVT003 | Error | `Kind` must be `Struct` or `Class`. |
| COHVT004 | Error | `AccessModifier` must be `Public`, `Internal` or `None`. |
| COHVT005 | Error | `HasImplicitOperators`, `HasIsValidMethod` or `HasCustomToString` must be `true` or `false`. |
| COHVT006 | Error | Only `String` accepts `Comparison`. Use `Ordinal` or `OrdinalIgnoreCase`. |
| COHVT007 | Error | `Include` is rooted or escapes the project or output directory. |

Package-boundary tests restore the packed SDK and build isolated consumer fixtures.
`VisualStudioMsBuildCompatibilityTests` scans shipped props and targets for the
two-argument `Path.GetFullPath` overload that .NET Framework MSBuild lacks.

The shared consumer workspace derives Cohesion SDK pins from the repository's SDK families
at the package version under test. Root `global.json` supplies only the .NET SDK settings.

## Non-goals

The base SDK produces a single image for a program. Application-wide image maps belong to the
AppHost build in `Fabric.Programs`.
