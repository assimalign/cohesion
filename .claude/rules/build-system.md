---
paths:
  - "**/*.csproj"
  - "**/*.props"
  - "**/*.targets"
  - "**/*.slnx"
  - "global.json"
  - "build/**"
  - "libraries/App/**"
  - "sdks/**"
  - "scripts/**"
  - ".github/workflows/**"
---

# Build System

Cohesion ships as a family of MSBuild SDKs paired with NuGet-distributed shared frameworks, modeled on `Microsoft.NET.Sdk` + `Microsoft.NETCore.App` / `Microsoft.AspNetCore.App`. Understanding this is essential when touching anything under `sdks/`, `libraries/App/`, a framework producer (`resources/<Area>/Assimalign.Cohesion.<Area>.Refs` / `.Runtime`), `scripts/`, `.github/workflows/sdk-smoke.yml`, `.github/workflows/release.yml`, or any `*.props` / `*.targets` file in `build/`.

## Centralized MSBuild logic — the most drift-prone area

**Shared build logic belongs in `.props` and `.targets` files**, not duplicated in every csproj. This is structurally implied by the build system but worth stating outright because it gets violated in long sessions.

Concrete rules:
- Before adding a `<PropertyGroup>` or `<ItemGroup>` to a csproj, check whether the same setup exists (or should exist) in:
  - `build/Targets/*.props` / `build/Targets/*.targets` — repo-wide build logic
  - `Directory.Build.props` / `Directory.Build.targets` in the relevant folder — scoped to a subtree
  - `resources/<Area>/Assimalign.Cohesion.<Area>.Runtime/Directory.Build.props` — an area framework's member list
  - `libraries/App/Assimalign.Cohesion.App.props` — App's kernel roots and the defaults every framework producer shares
- If two or more sibling csprojs would carry the same block, the block belongs in shared build config. Lift it.
- Per-project `<Version>` overrides are forbidden — `$(CohesionVersion)` in `build/Targets/Build.Version.props` is the single source of truth.
- `TargetFramework`, `LangVersion`, `EnablePreviewFeatures`, `IsAotCompatible`, etc. are centrally set. Don't duplicate them per project unless the project genuinely deviates from the repo default.
- Package versions live in `build/Targets/Build.References.Packages.targets`. Add the version there, then use `CohesionPackageReference` in the consuming csproj.

When in doubt: search for the property name in `build/Targets/` first. If it's already there, extend the central definition; don't override locally.

When editing project files, prefer Cohesion-specific MSBuild items over stock items wherever one exists — not just the ones enumerated here.

### One item type per ItemGroup

Each `<ItemGroup>` contains only one item element type. Group like XML elements together:
`CohesionProjectReference`, `CohesionPackageReference`, `CohesionSharedSource`, `Compile`, `None`,
and every other item type each get their own `<ItemGroup>` block. Do not mix different item types
under the same parent, even when they serve the same feature or share a condition.

Multiple items of the same type belong together when their conditions and evaluation order allow it:

```xml
<ItemGroup>
  <CohesionProjectReference Include="Assimalign.Cohesion.Core" />
  <CohesionProjectReference Include="Assimalign.Cohesion.Http" />
</ItemGroup>
<ItemGroup>
  <CohesionSharedSource Include="Assimalign.Cohesion.Core" Module="ComponentIntegration" />
</ItemGroup>
```

This applies to `.csproj`, `.props`, and `.targets` files, including item groups inside targets.
Preserve conditions and evaluation order when splitting or consolidating groups; separate groups
of the same item type are appropriate when those semantics require them.

### Shipped props and targets must evaluate under Visual Studio's MSBuild

Visual Studio evaluates projects with the **.NET Framework** MSBuild inside `devenv`, while every
command-line loop here (`dotnet build`, `dotnet test`, the SDK package-boundary tests) uses Core
MSBuild. A property function that exists only on .NET Core evaluates cleanly on the command line
and then fails **every** consumer's project load in the IDE with MSB4186 "Invalid static method
invocation syntax". The one that bit twice is the two-argument `Path.GetFullPath`:

```xml
<!-- Wrong: .NET Framework has no GetFullPath(path, basePath) overload. -->
<_Full>$([System.IO.Path]::GetFullPath('$(Relative)', '$(MSBuildProjectDirectory)'))</_Full>
<!-- Right: MSBuild's own helper, identical semantics on both runtimes. -->
<_Full>$([MSBuild]::NormalizePath('$(MSBuildProjectDirectory)', '$(Relative)'))</_Full>
```

Use `[MSBuild]::NormalizePath` / `NormalizeDirectory` for relative-to-absolute path math in any
shipped `.props` or `.targets`. `sdks/Assimalign.Cohesion.Sdk/Tasks/tests/VisualStudioMsBuildCompatibilityTests.cs`
scans `sdks/**` for the two-argument form; before declaring MSBuild work done, also evaluate one
consumer with Visual Studio's MSBuild (`vswhere -latest -prerelease -find MSBuild\**\Bin\MSBuild.exe`,
then `MSBuild.exe <consumer>.csproj -t:Restore`), because nothing else in the loop runs it.

## The consumer experience

```xml
<Project Sdk="Assimalign.Cohesion.Sdk.Web">
    <PropertyGroup>
        <TargetFramework>net11.0</TargetFramework>
    </PropertyGroup>
</Project>
```

Plus a `global.json` pinning every Cohesion SDK in the chain:

```json
{
    "sdk": {
        "version": "11.0.100",
        "rollForward": "latestFeature"
    },
    "msbuild-sdks": {
        "Assimalign.Cohesion.Sdk":     "11.0.0",
        "Assimalign.Cohesion.Sdk.Web": "11.0.0"
    }
}
```

The SDK pin check in `sdks/Assimalign.Cohesion.Sdk/Targets/Assimalign.Cohesion.Sdk.PinValidation.targets` requires .NET SDK >= 11.0.100 (`COHSDK002`); the repository's `global.json` is the canonical example.

No installer required. Resource consumers get the hosting kernel and their area framework through the chain `Sdk.<Domain>` → `Sdk` (base) → `Microsoft.NET.Sdk`. Direct base-SDK consumers get build tooling only and choose packages/frameworks explicitly.

### Program tier entries

A program that uses `Assimalign.Cohesion.SourceGeneration` can declare one item per named entry.
Use `Include` for the tier name, `Entry` for the qualified declaring type and method,
and `Stateful` to describe the tier's state requirement for publishing.

```xml
<ItemGroup>
  <CohesionTierEntry Include="worker"
                     Entry="Example.Service.TierEntries.RunWorkerAsync"
                     Stateful="false" />
</ItemGroup>
```

The repository build forwards the items as compiler-visible `AdditionalFiles` metadata.
The generator emits a public `ProgramBridge.RunTierAsync(string? tier, string[] args)` in
`Assimalign.Cohesion.Generated.<assembly name>`. It calls the named entry or, when the tier
is null or empty, the program's own `Main`. A program project that sets `CohesionProgramResourceType`
emits its bridge by default, even with only a primary entry. Set `CohesionGenerateProgramBridge=false`
to turn off bridge generation for a primary-only program. COHTIER0001 is a build error when a tier entry cannot
be called as `public static Task<int> Method(string[] args)`. `Stateful` is metadata for publishers.

## Each SDK auto-includes one or more `<FrameworkReference>`s

| Consumer SDK | Auto-included frameworks |
| --- | --- |
| `Assimalign.Cohesion.Sdk` | none |
| `Assimalign.Cohesion.Sdk.Web` | `App` + `App.Web` |
| `Assimalign.Cohesion.Sdk.Database` | `App` + `App.Database` |
| `Assimalign.Cohesion.Sdk.<Domain>` | `App` + `App.<Domain>` |

The base SDK declares `KnownFrameworkReference` entries for every framework in `sdks/Assimalign.Cohesion.Sdk/Targets/Assimalign.Cohesion.Sdk.FrameworkReference.props`, so explicit references resolve even in a base-only project. Each resource-area SDK sets its executable marker before importing the base props, then adds both implicit references under `CohesionAutoIncludeAppFramework != false`.

### The shared framework's `Microsoft.Extensions.*` assemblies are hidden

Since .NET 11, `Microsoft.NETCore.App` carries `Microsoft.Extensions.*.Abstractions`, `Options`,
`Primitives` and the Logging and Options source generators. Cohesion takes no `Microsoft.Extensions`
dependency, so the base SDK removes those assemblies from the compile references and those
generators from the analyzers after the targeting pack resolves (owner decision, 2026-12-08: the
partial hide). The target is `Targets/Assimalign.Cohesion.Sdk.FrameworkExtensions.targets`,
imported by the base `Sdk.targets`, so every chained SDK gets it. In-repo projects build on
`Microsoft.NET.Sdk` and import the same file through `build/Targets/Build.References.Framework.targets`.

- Code that names one of their types fails with CS0234. The assemblies stay in the shared framework
  at run time: a framework cannot be subset.
- Only `Reference` and `Analyzer` items whose `FrameworkReferenceName` is `Microsoft.NETCore.App`
  are removed. A NuGet package that brings `Microsoft.Extensions.*` is a package reference and is
  untouched.
- A package compiled against one of these types fails with CS0012 where such a type appears in
  what the consumer uses. `CohesionHideFrameworkExtensions=false` turns the hide off for one project.
- cohesion-platforms carries the same target in its own build, because it consumes Cohesion as
  packages on `Microsoft.NET.Sdk`.

## Each framework is two NuGet packages

For framework `Assimalign.Cohesion.App.<Domain>`:

- **`Assimalign.Cohesion.App.<Domain>.Ref`** — targeting pack (compile-time reference assemblies). Contains `ref/<tfm>/*.dll` plus `data/FrameworkList.xml`.
- **`Assimalign.Cohesion.App.<Domain>.Runtime.<rid>`** — per-RID runtime pack (implementation assemblies). Contains `runtimes/<rid>/lib/<tfm>/*.dll` plus `data/RuntimeList.xml`. One package per RID; the supported set is declared on the `KnownFrameworkReference`'s `RuntimePackRuntimeIdentifiers`.

Each `<File>` entry in either manifest carries an `AssemblyVersion`, a `FileVersion`, and a `PublicKeyToken`. The .NET SDK's conflict resolution compares them with any other copy of the same assembly in a consumer's build. The values come from one of two sources, chosen by name:

- **A Cohesion assembly** (`Assimalign.Cohesion.*`) is stamped without opening the DLL: both versions are `$(CohesionVersionPrefix).0`, and the token is `$(CohesionPublicKeyToken)`, which is empty because the assemblies are unsigned.
- **A package-delivered member** (any other name; see *Framework membership*) keeps the package's own values, which the writer reads from the DLL the pack collects. A Cohesion stamp is wrong both ways. Once `$(CohesionVersionPrefix)` passes the package's assembly version, a self-contained `Sdk.<Area>` application keeps the framework's older copy over its own newer serviced package. Until then, the stamped file version loses to every copy with the same assembly version, older ones included.

The .NET SDK's `ProcessFrameworkReferences` machinery resolves these at restore time and auto-restores from configured NuGet feeds when not already extracted.

## Framework producer projects

Each framework's two packages come from two **producer** projects: a Refs producer for the targeting pack and a Runtime producer for the per-RID runtime packs. A producer is a packaging shell, not a library. It compiles nothing of its own, and its framework membership comes from the framework's member list (see *Framework membership*), not from references written in the csproj.

**Naming convention.** A producer project is named for the area that owns it, not for the framework it produces. Everything a consumer sees (the assembly, the package ids, the framework name) carries the `App` segment, for two reasons of its own. It marks a shared framework, as `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` do. And the Runtime producer's assembly is the framework's umbrella DLL, which sits in the framework beside the area root: without the segment, `Assimalign.Cohesion.App.<Area>` would be `Assimalign.Cohesion.<Area>`, the area root's own assembly name. Until the first public release these names may change on their merits like any other:

| | App framework | Area framework (`<Area>` = a folder under `resources/`) |
| --- | --- | --- |
| Framework (`CohesionFrameworkName`) | `Assimalign.Cohesion.App` | `Assimalign.Cohesion.App.<Area>` |
| Refs producer | `libraries/App/Assimalign.Cohesion.App.Refs/src/Assimalign.Cohesion.App.Refs.csproj` | `resources/<Area>/Assimalign.Cohesion.<Area>.Refs/src/Assimalign.Cohesion.<Area>.Refs.csproj` |
| Refs `AssemblyName` | `Assimalign.Cohesion.App.Refs` | `Assimalign.Cohesion.App.<Area>.Refs` |
| Refs `PackageId` | `Assimalign.Cohesion.App.Ref` | `Assimalign.Cohesion.App.<Area>.Ref` |
| Runtime producer | `libraries/App/Assimalign.Cohesion.App.Runtime/src/Assimalign.Cohesion.App.Runtime.csproj` | `resources/<Area>/Assimalign.Cohesion.<Area>.Runtime/src/Assimalign.Cohesion.<Area>.Runtime.csproj` |
| Runtime `AssemblyName` (the umbrella DLL) | `Assimalign.Cohesion.App` | `Assimalign.Cohesion.App.<Area>` |
| Runtime `PackageId` | `Assimalign.Cohesion.App.Runtime.<rid>` | `Assimalign.Cohesion.App.<Area>.Runtime.<rid>` |

What follows from it:

- **Both producers declare `AssemblyName`.** The project name has no `App` segment, so the default assembly name would drift to `Assimalign.Cohesion.<Area>.Refs`. The Runtime producer's assembly is the framework's umbrella DLL, which the member list names; the Refs producer's is the framework name plus `.Refs`.
- **Both declare `CohesionFrameworkName` and `CohesionFrameworkKind`** (`Ref` or `Runtime`) and import `$(CohesionRepositoryDirectory)libraries\App\Assimalign.Cohesion.App.props` and `.targets`. The props carry the producer defaults: the framework TFM, the `VersionPrefix`/`VersionSuffix` mapping, and a package `Description` worded from the framework name instead of the project name.
- **The Refs producer references its sibling Runtime producer** (`..\..\Assimalign.Cohesion.<Area>.Runtime\src\Assimalign.Cohesion.<Area>.Runtime.csproj` with `ReferenceOutputAssembly="false"`), and `App.targets` locates that sibling's `bin/` by the same convention. A Refs producer with no `.Runtime` sibling cannot pack.
- **An area's producers carry a `Directory.Build.props` each.** The Runtime producer's holds the `App.<Area>` member list; the Refs producer's only imports it (*Framework membership*).
- **`Assimalign.Cohesion.<Area>.Refs` and `Assimalign.Cohesion.<Area>.Runtime` are reserved project names** in every area. No library may use them.
- **The resource guards skip an area's two producers by exact identity**: the conventional name for that area and kind, declaring that area's framework. The Runtime producer references the whole framework, the hosting module and the `Hosting.*` closure included, so COHRES001, COHRES002, and COHRES004 do not apply to it. A project that matches only part of that identity is guarded like any library (`resource-areas.md`).
- **One function resolves producer paths:** `Get-CohesionFrameworkProjectPath` in `scripts/modules/CohesionPackaging.psm1`, used by `Install-Local.ps1`, the release pack plan, and `Assert-CohesionReleaseInventory`. The inventory check fails for any csproj that declares a `CohesionFrameworkName` but sits off its conventional path, declares a different `AssemblyName`, or belongs to a family the release does not ship. That includes a producer recreated under the retired top-level `frameworks/` folder.
- **Producers stay out of the area workflows' `projects` matrices.** `sdk-smoke.yml` packs every framework (`Pack-Release.ps1 -SkipLibraries`) and consumer-tests App, App.Web, and App.Database; `release.yml` packs them for release. They have no source files, so the blind-spot census does not ask for a matrix entry either.

## Framework membership

Each area framework's member list is written by hand, once, beside the producer that ships it. There is no generator, no generated file, and no maintenance command.

- **An area framework's list lives in its Runtime producer:** `resources/<Area>/Assimalign.Cohesion.<Area>.Runtime/Directory.Build.props`. The file imports the area's own `..\Directory.Build.props`, then declares one unconditioned `<ItemGroup>` whose first entry is the umbrella assembly, `Assimalign.Cohesion.App.<Area>`.
- **The Refs producer reads the same list.** `resources/<Area>/Assimalign.Cohesion.<Area>.Refs/Directory.Build.props` is a one-line import of `..\Assimalign.Cohesion.<Area>.Runtime\Directory.Build.props`, so both producers see one list and the area chain is imported once.
- **The list takes no condition.** MSBuild reads `Directory.Build.props` before the csproj body sets `$(CohesionFrameworkName)`, so a condition on it would never match there; the file's location already scopes the list to the area's two producers.
- **App's group and the producer defaults stay in `libraries/App/Assimalign.Cohesion.App.props`**, which every producer imports from its body. App's group (kernel roots, umbrella, root Core generator) is conditioned on `$(CohesionFrameworkName)` so it lights up only in App's producers. The condition is property-based, not `%(Framework)` metadata, because MSBuild forbids item-metadata references in top-level `ItemGroup` conditions (MSB4190).

An area list uses three items:

| Item | Ref pack | Runtime pack |
| --- | --- | --- |
| `CohesionFrameworkAssembly` (public) | shipped, listed in `FrameworkList.xml` | shipped, listed in `RuntimeList.xml` |
| `CohesionFrameworkPrivateAssembly` (runtime-only) | absent | shipped, listed in `RuntimeList.xml` |
| `CohesionFrameworkAnalyzer` | bundled under `analyzers/dotnet/cs` | — |

```xml
<!-- resources/Web/Assimalign.Cohesion.Web.Runtime/Directory.Build.props -->
<Project>
    <Import Project="..\Directory.Build.props" />
    <ItemGroup>
        <CohesionFrameworkAssembly Include="Assimalign.Cohesion.App.Web" />
        <CohesionFrameworkAssembly Include="Assimalign.Cohesion.Http" />
        <!-- ...etc... -->
        <CohesionFrameworkAnalyzer Include="Assimalign.Cohesion.SourceGeneration.Web" />
    </ItemGroup>
</Project>
```

### Adding a library to an area framework

Add a line to the area's Runtime `Directory.Build.props`: `CohesionFrameworkAssembly` for a public member, `CohesionFrameworkPrivateAssembly` for a runtime-only implementation detail.

```xml
<CohesionFrameworkAssembly Include="Assimalign.Cohesion.Scheduler.Jobs" />
```

The Runtime csproj converts the public items to `<CohesionProjectReference>` items and `App.targets` adds the private ones; `build/Targets/Build.References.Projects.targets` resolves both to matching csprojs under `libraries/**` or `resources/**`. CopyLocal puts the library's DLL into the Runtime project's bin, and `App.targets` packs it into the framework's NuGet packs along with matching entries in `FrameworkList.xml` and `RuntimeList.xml`. Validation in `App.targets` hard-fails if a listed assembly isn't on disk after the build, so a typo or missing project surfaces loudly. The framework tests compute every area's shipped closure and reject a missing public/private entry.

**Package-delivered assemblies are members too.** A member that takes a `CohesionPackageReference` on a package outside `Microsoft.NETCore.App` needs that package's assembly at run time, and an `Sdk.<Area>` application has no reference to the package. The framework lists the assembly by name, beside the members: public when a member's public API exposes its types (`System.Threading.RateLimiting` in `App.Web`, because `RateLimitingPolicy` takes a `PartitionedRateLimiter<IHttpContext>`), private otherwise. The name resolves to no project. Every Runtime producer sets `CopyLocalLockFileAssemblies` (in `App.props`), so the package's runtime asset reaches the producer's bin through the member's project reference, and the pack collects it there like any member. Its manifest entries keep the package's own versions and token (*Each framework is two NuGet packages*). The framework tests read each closure member's package references. They reject a package the framework does not carry, and a package entry no member references. The App framework's packages count for every area. The tests read direct package references only, and the packages assume the assembly name equals the package id.

Base App is different: never add a library directly to its assembly list. `@(CohesionAppKernelRoot)` in `App.props` is the sole policy input, and `App.targets` derives the transitive Assimalign project-reference closure plus the umbrella assembly. The roots are Hosting, Connections and its StreamAbort, StreamLimits, and Tls siblings, the host-composed configuration providers, Logging.Console, Logging.EventSource, OpenTelemetry, DependencyInjection, and FileSystem.Physical. Everything outside that hosting kernel remains an ordinary package. The derivation walks project references only, so the kernel's package-delivered assemblies would be App's one explicit list, as `CohesionFrameworkPrivateAssembly` items in App's group; the kernel references no package today.

Every area hosting module reaches Connections, so App carries it once for all area frameworks.

## Cross-resource dependencies (private implementation details)

A library sometimes needs another library as an internal implementation detail without exposing that dependency to its consumers (canonical example: `Assimalign.Cohesion.Database` uses `Assimalign.Cohesion.Web` for HTTP transport, but `Sdk.Database` consumers should see database types only). Two coordinated items make this work:

- **`CohesionPrivateProjectReference`** (in the library csproj) — resolves by name like `CohesionProjectReference`, but emits `PrivateAssets="all"`: compiles in and CopyLocals, yet never appears as a `<dependency>` in the library's `.nupkg`.
- **`CohesionFrameworkPrivateAssembly`** (in the owning framework's list, `resources/<Area>/Assimalign.Cohesion.<Area>.Runtime/Directory.Build.props`) — the framework's Runtime pack ships the DLL (listed in `RuntimeList.xml`), but the Ref pack omits it, so consumers never see the types in IntelliSense while the host resolves them at run time.

```xml
<!-- library csproj -->
<CohesionPrivateProjectReference Include="Assimalign.Cohesion.Web" />
<!-- resources/Database/Assimalign.Cohesion.Database.Runtime/Directory.Build.props -->
<CohesionFrameworkPrivateAssembly Include="Assimalign.Cohesion.Web" />
```

Privacy is enforced at the package boundary, not the type system — keep cross-library uses of the private dep `internal`, and expose proxy types publicly if hosts need to configure the underlying piece. Forgetting the `Private` variants either leaks the dep into the `.nupkg` (used `CohesionProjectReference`) or crashes the host at run time (missing `CohesionFrameworkPrivateAssembly`). A leak surfaces downstream as a `CS0012` for the consumer, because the private assembly isn't in their reference graph.

## Value types

Use `CohesionValueType` in repository projects and `ValueType` in SDK consumers. Both require
`RuntimeType` and `Namespace`. Only the repository item accepts `Ulid`, which Core defines.
Both tasks compile the generator in `build/Tasks/shared/ValueTypes/`. The SDK links its files
with `Compile` because the `CohesionSharedSource` index covers only libraries and resources.
Keep each output directory private to the generator. It rejects paths outside it with
`COHVT007` and needs the full item list to remove orphans. See the
[metadata and generated contracts](../../docs/build/MSBUILD_COHESION_PROPS.md#value-types).

## Resource hosting-isolation guards

`build/Targets/Build.Rules.targets` enforces hosting isolation within resource areas.

- **COHRES001** rejects references to an area's exact `<Area>.Hosting` module, and rejects
  references to `<Area>.Hosting.<Suffix>` integrations from roots and features. Each assembly is
  filtered against the project's named exemptions independently. `<Area>.Testing` is the standing
  exemption holder for the exact module.
- **COHRES002** checks direct references of the exact runtime module. Since the owner decision
  of 2026-10-09, it rejects only same-area `<Area>.Testing`, framework-producer, and harness
  projects (`resource-areas.md`).
- **COHRES004** rejects `Assimalign.Cohesion.Hosting` and every `Assimalign.Cohesion.Hosting.*`
  assembly for roots and features. Only `<Area>.Hosting`, `<Area>.Hosting.<Suffix>`, and
  `<Area>.Testing` may depend on that closure. The hosting family is classified case-insensitively.

COHRES001 and COHRES004 inspect the direct/transitive project-reference graph before
assembly resolution and the complete `ReferencePath` closure after `ResolveAssemblyReferences`. The
latter catches package assets and raw `<Reference>`+`HintPath` routes. Tests, examples, samples, and
fixtures are exempt from these guards. An area's two framework producers are exempt by exact
identity (see *Framework producer projects*).

## Library and SDK boundary guard (COHLIB001)

Resources consume libraries; libraries and SDKs never depend on resources.
`build/Targets/Build.Rules.targets` enforces it with **COHLIB001**, which applies to every
non-harness project under `libraries/**`, `fabric/**` or `sdks/**`:

- **Layer 1** rejects any `@(ProjectReference)` whose full path is under `resources/**`. The
  name-only `CohesionProjectReference` and `CohesionPrivateProjectReference` items are converted to
  `ProjectReference` at evaluation, and the restore-discovered transitive references are present
  before `ResolveAssemblyReferences`, so every route is judged by the referenced project's path.
  A `ReferenceOutputAssembly="false"` reference is checked too: a build-order dependency is still
  a dependency.
- **Layer 2** rejects any `@(ReferencePath)` assembly whose name matches a `resources/**` project.
  That catches a package-delivered copy or a raw `<Reference>`+`HintPath`. The name set is the
  `resources\` half of the index in `Build.References.Projects.targets`. It is re-globbed with the
  same expression because that file removes its index once references are converted. Names
  compare case-insensitively.

**The same-area SDK exception.** A project under `sdks/Assimalign.Cohesion.Sdk.<Area>/`
may reference `resources/<Area>/**`: an area SDK's build tasks may reuse that area's own
declaration contract. The precedent is `Sdk.Database.Tasks → Database.Sql.Schema`. The exception is
decided by path in both layers. It never covers another area. The base SDK
(`sdks/Assimalign.Cohesion.Sdk/`) has no area, so it may not reference `resources/**` at all. The exact
Fabric.ResourceManager.Hosting source project may reference and resolve `resources/` projects
(decided 2026-12-09). See [fabric.md](fabric.md) for the fabric boundary.

- **Harnesses are exempt by path:** `tests`, `examples`, `samples`, and `fixtures` as complete
  path segments, matched case-insensitively. The match runs against the path
  **relative to the repository root**, so a checkout under a folder named `tests` or `libraries`
  is not misread.
- **There is no opt-out property.** A library that "needs" a resource type is missing a contract
  in `libraries/`: move the seam there and let the resource package implement it.
- **The scope is computed from strings.** `Path.GetFullPath` takes one argument, and the relative
  path comes from `StartsWith`/`Substring`. It evaluates the same under Visual Studio's .NET
  Framework MSBuild, Core MSBuild, and on Unix.

Further changes to COHLIB001 are architectural decisions, on the same
terms as the resource guards (`resource-areas.md`).

## Adding a new framework + SDK domain

```powershell
# 1. Create the resources/<Name>/ folder if it doesn't exist.

# 2. Generate the SDK and framework producer scaffold.
#    The producers land at resources/<Name>/Assimalign.Cohesion.<Name>.Refs and
#    .Runtime, named per "Framework producer projects" above, each with its
#    Directory.Build.props; the area's own Directory.Build.props is written
#    when missing:
pwsh scripts/New-CohesionDomainScaffold.ps1 -Name <Name>

# 3. Wire it up (currently manual; mirrors existing entries):
#    a. Add a KnownFrameworkReference block to
#       sdks/Assimalign.Cohesion.Sdk/Targets/Assimalign.Cohesion.Sdk.FrameworkReference.props
#    b. List the framework's members in the new Runtime producer's
#       resources/<Name>/Assimalign.Cohesion.<Name>.Runtime/Directory.Build.props
#       (see "Framework membership")
#    c. Add the framework name to $script:CohesionReleaseFramework and the SDK
#       name to $script:CohesionReleaseSdk in
#       scripts/modules/CohesionPackaging.psm1. Install-Local.ps1 and
#       the release pack plan both read those lists; without the entries the new
#       family builds locally but never ships
#    d. Add the producer pair and the new Directory.Build.props files to
#       resources/<Name>/Assimalign.Cohesion.<Name>.slnx,
#       resources/Assimalign.Cohesion.Resources.slnx, and the root
#       Assimalign.Cohesion.slnx

# 4. Verify locally:
pwsh scripts/Install-Local.ps1
```

The scaffold script is idempotent: re-running skips anything already on disk.

Step 3c is guarded, not merely documented: `Assert-CohesionReleaseInventory` fails if an `sdks/<name>` SDK or a framework producer exists on disk but is missing from the release lists, so forgetting it turns the next release red rather than shipping a family short. The same check fails a producer that sits off its conventional path or declares a different `AssemblyName`.

## Versioning

`$(CohesionVersion)` lives in `build/Targets/Build.Version.props` and is the single source of truth. Every Cohesion package — SDK, Ref pack, Runtime pack, library — shares this version. Bumping is a one-line edit.

The current version line is `<CohesionPatchVersion>0-preview.1</CohesionPatchVersion>`, which resolves to `11.0.0-preview.1`. Rule of record: **cohesion's version never sorts below any version published to nuget.org.** nuget.org never deletes a version, so it is the feed the line answers to. GitHub Packages is the staging and CI feed: until the first public release a version there may be deleted (the `10.0.*` line is), and the line need not sort above a deleted one. No version used on either feed is reused, because NuGet caches a package by id and version. Inspect both feeds before selecting a line, and bump `main` immediately after tagging so development never moves behind a published version.

Local packages are distinct: `Install-Local.ps1` appends `.local` to the canonical prerelease (`11.0.0-preview.1.local`) and refuses a stable canonical line until its post-tag bump lands. Release packages reject the reserved `local` identifier. CI packages go the other way: they extend the canonical version's **predecessor** (`11.0.0-preview.0.ci.<run>` while the canonical line is `11.0.0-preview.1`), because anything appended to the canonical prerelease sorts above it. The complete CI, staging, promotion, post-tag, and rate-limit policy is in [`docs/VERSIONING_RELEASE_POLICY.md`](../../docs/VERSIONING_RELEASE_POLICY.md).

The framework producer defaults in `libraries/App/Assimalign.Cohesion.App.props`, which every producer imports, set `VersionPrefix` and `VersionSuffix` from `CohesionVersionPrefix` and `CohesionVersionSuffix` so Microsoft.NET.Sdk's default `VersionPrefix=1.0.0` doesn't win. **Don't remove that mapping** — it is what keeps framework `.nupkg` versions aligned with the SDK without feeding a prerelease suffix to `AssemblyVersion`. It lived in `frameworks/Directory.Build.props` until the producers moved into their areas.

## Dev loop: `Install-Local.ps1`

Packs all SDKs + framework families (Ref + per-RID Runtime each) into the in-tree feed at `_out/packages/`, using the canonical prerelease plus `.local`. Before rebuilding, it removes only that local-version cache entry for each selected SDK/framework/library package and prunes stale library/resource package files from the flat feed by exact package id. Consumers restore from that feed via a `nuget.config` mapping `Assimalign.Cohesion.*` to it — the repo does not currently check one in, so add the mapping in the consumer (or a local repo-root `nuget.config`) when smoke-testing.

Flags worth knowing:
- `-Configuration Release` — Release pack (default Debug)
- `-Rids 'win-x64','linux-x64',...` — cross-RID runtime packs (default: host RID)
- `-SkipSdks` / `-SkipFramework` — iterate one half without the other
- `-Force` — bypass the locked-DLL check (see "Recovery from a wedged dev loop" below)

The script's first step is a guard: it tries to open every cached `Assimalign.Cohesion.Sdk[.Family].Tasks.dll` under `~/.nuget/packages/` for exclusive write. If anything (most commonly Visual Studio) has the DLL loaded, it refuses to proceed rather than producing a half-replaced cache. Close VS, then re-run.

## Recovery from a wedged dev loop

If `Install-Local.ps1` aborts with "Cached Cohesion SDK Tasks DLL is file-locked":

1. Close Visual Studio fully (`Get-Process devenv` should return nothing).
2. Optional: kill any leftover dotnet host that still has the DLL loaded (the script tells you the PID).
3. Re-run `Install-Local.ps1`.

If a consumer build complains about an `Assimalign.Cohesion.Sdk` it can't resolve, the usual cause is a missing pin in `global.json`'s `msbuild-sdks` block. `<Import Sdk="X">` chains do not honor inline-version syntax — the consumer's `global.json` must pin every SDK that appears anywhere in the chain.

## CI pipeline summary

Per-area CI and the publish-less SDK consumer smoke prove the branch; **the release pipeline alone ships release versions.** The one other publisher, `ci-packages.yml`, stages CI-channel builds of `main` and of open pull requests in GitHub Packages and nowhere else. Nothing else publishes.

### Runner selection — the `CI_RUNNERS` variable

A job never names a runner label directly. It writes the GitHub-hosted label it wants and looks it
up in the `CI_RUNNERS` organization variable, a JSON object from hosted label to replacement label:

```yaml
runs-on: ${{ fromJSON(vars.CI_RUNNERS || '{}')[matrix.os] || matrix.os }}
runs-on: ${{ fromJSON(vars.CI_RUNNERS || '{}')['ubuntu-24.04'] || 'ubuntu-24.04' }}
```

A label the variable omits, or an unset variable, runs on the GitHub-hosted runner. So the runner
provider (Blacksmith since 2026-11) changes in the variable, per OS, without editing a workflow,
and `matrix.os` keeps the hosted label, so job names and required-check names do not change.
`release.yml` and the extension and IDE workflows it calls use GitHub-hosted runners for
releases. Standalone extension and IDE CI use `CI_RUNNERS`.
`sdk-smoke.yml` joins once PR #1869 merges. `resource-database.yml` also widens its OS list
(below) when the variable carries `macos-latest`.

### Per-area CI — `library-*.yml`, `resource-*.yml`

Path-filtered on push, each workflow lists its area's projects and hands the whole list to the shared composite action at `.github/actions/build/action.yml`, one job per OS. The action restores, builds, and tests. **It does not pack or push** — publishing from there had every area workflow racing to push a package built from whatever was on `main`, at a version that had passed no release gate. These workflows declare `permissions: contents: read` only.

Runner slots, not job time, bound CI latency. The organization's plan runs at most 20 jobs at
once, 5 of them macOS. Before the settings below, one push touching every workflow fanned out to
about 700 single-project jobs. In run `38714836423`, Web's legs ran 1.5 to 2.5 minutes each after
waiting 66 to 108 minutes on average. The settings that follow from that:

- **One job per area per OS.** The workflow's `strategy.matrix.projects` is a list holding one
  list (`projects: [[ ... ]]`), so it is a single matrix value. The action receives it whole as
  `projects: ${{ toJSON(matrix.projects) }}`. The release inventory guard reads the same list, so
  a project is still added to CI by adding one line there. Building each project in its own job
  rebuilt the shared reference closure once per project. The whole Web area (36 projects, 4,153
  tests) restores, builds and tests in 5.6 minutes on a 4-core Linux machine; its 38 Linux jobs
  had used 56 job-minutes. `release.yml` still validates one package per leg through the action's
  `project` input.
- **The action restores and builds once.** It writes the projects and their test projects into a
  transient `.slnx` for `dotnet restore` and a transient traversal project in `$RUNNER_TEMP` for
  `dotnet build`. The solution goes in `obj/` under the projects' deepest common folder, because a
  solution restore resolves `msbuild-sdks` pins from the `global.json` nearest the solution, not
  the project. Database.Testing's E2E fixture resolves its Cohesion SDKs only through the
  generated `resources/Database/global.json`. The step fails if a planned project's nearest
  `global.json` differs from the solution's. The build does not go through the solution: a
  solution build unsets `Configuration` for references outside it
  (`ShouldUnsetParentConfigurationAndPlatform`), so they would build as Debug. The traversal's
  `MSBuild` task hands each project the global properties
  `dotnet build <project> --configuration Release` would. Both cover test projects that do not
  reference their library.
- **Every project still reports.** The test step runs each test project in turn, continues past
  a failure, and also runs after a failed build, so a test project that did not build reports as
  failed. It writes a per-project table (result, test counts, seconds) to the job summary and an
  error annotation per failed project. No check consumes per-project check runs: `main` has no
  required status checks, and `release.yml` validates every package itself.
- **Windows and macOS run on `main`.** Each matrix selects its OS list with
  `fromJSON((github.ref == 'refs/heads/main' || inputs.all-os) && <all three> || <ubuntu>)`.
  Other pushes and pull requests run Linux only. Every workflow takes `workflow_dispatch` with a
  boolean `all-os` input, so a branch with platform-specific changes (paths, sockets, TLS,
  processes) can run all three before it merges. `release.yml`'s `validate-consumer` job stays
  three-OS unconditionally. **`resource-database.yml` runs all three on every pull request and
  every push to `main`** once `CI_RUNNERS` maps `macos-latest` (its condition adds
  `|| fromJSON(vars.CI_RUNNERS || '{}')['macos-latest']`): the Linux-only default exists for
  GitHub's 5-job macOS cap, which a runner provider without one removes.
- **A workflow with a `pull_request` trigger runs `push` only on `main`** (owner, 2026-12-16).
  Its `push` trigger lists `branches: [main]`, so a commit to a pull request's branch runs each
  check once, through `pull_request`, and every merge still runs on `main` with the Windows and
  macOS legs. A path-filtered workflow without a `pull_request` trigger keeps `push` on every
  branch, which is how pull requests see it. `ci-packages.yml` publishes from `main` pushes and
  same-repository pull requests.
- **Superseded runs are cancelled.** Each per-area workflow's `concurrency` group is the workflow
  plus the ref, with `cancel-in-progress: true`, so a newer push to a branch or pull request
  cancels the older run. Every `main` commit gets its own group (the run id), so no `main` run is
  cancelled or queued behind another. Superseded feature-branch runs used at least 872
  job-minutes, 570 of them macOS, from 2026-10-11 to 2026-10-15.
- **Every matrix sets `fail-fast: false`** (#1093). One failing Http leg on macOS cancelled 21
  queued legs in run `38714836433`, so the rerun repeated them all.
- **Shared build infrastructure triggers every area.** Each per-area workflow's path filter lists
  `.github/actions/build/**`, `global.json`, the root and area `Directory.Build.props`/`.targets`,
  `build/Build.props`/`.targets`, `build/Targets/**`, and `build/Tasks/**`. Before, a change to
  the action, the SDK pin, or a package version in `Build.References.Packages.targets` ran only
  the Database workflow.

No job caches NuGet packages or the .NET SDK, because a cache would cost about what it saves.
Package downloads took about 2 s per leg on Linux and macOS and about 15 s on Windows. Restore
time is MSBuild graph evaluation, which a cache does not skip. One leg's package folder is 314 MB
unpacked, and downloading and extracting it costs about as much as downloading the packages.
`setup-dotnet` spends 8 s on Linux and 35 to 45 s on Windows. Most of the Windows time is archive
extraction, which a cache restore repeats. Revisit if a job starts restoring large packages on
every run.

The Database workflow follows the same settings, with one job outside the shape.
Database.Testing's tests build the real Sdk.Database SampleHost, so they need packed SDKs and
frameworks. A pack job runs `Install-Local.ps1` once, and the `database-testing` job builds
Database.Testing through the action's `project` input, one leg per OS. The project stays in the
build list because the inventory guard reads only that list. A step in the build job removes it
from the projects handed to the action. Off `main` the pack job packs only `linux-x64`, the one
E2E leg that runs there.

The shared test step uses a five-minute blame hang timeout and mini dumps. Recent healthy runs
completed the Http.Connections test step in at most 78 seconds and Web.Hosting's in 41 seconds
(runs `38563034652` and `38558592445`).

Job limits are sized from whole jobs, not from test steps, because restore and build dominate.
Per-area jobs keep `timeout-minutes: 30`. The largest consolidated area, Web, took 5.6 minutes on
Linux locally; Windows legs ran about 1.55 times as long as Linux legs in run `38714836423`, which
puts Web on Windows near 10 minutes with setup. Re-measure from the first `main` runs of the
consolidated jobs and resize under the rule below if any leg passes 15 minutes.

Templates is the exception. Its job packs the local feed, and the slowest successful job took
32m30s (run `38563045950`), so it has `timeout-minutes: 75` under the rule below. The first 30-minute
limit cut off a healthy macOS job.
Database's build job starts at `timeout-minutes: 60` until its first `main` runs measure it.
Run `38740702835`'s single-project legs bound it at 29 minutes on Linux and 42 on Windows
(the shortest leg plus every other leg's time beyond it, which counts the shared closure build
more than once). The first consolidated Linux job took 10.2 minutes (run `38797738233`).
On failure, the action uploads `TestResults/<project>/**/Sequence_*.xml` and dumps as one
artifact per job, named for the project (release legs) or the area category, OS, architecture,
job, and attempt, and retained for seven days. Ordinary failures
without blame output do not create an artifact. The hang timeout diagnoses a stuck test; the job
limit also bounds a stuck restore or build.

SDK smoke and release test-job limits use completed successful job durations (`started_at` to
`completed_at`), taking the maximum across all matrix legs in the latest five successful runs on
any branch (or all successful runs when fewer exist). Double the maximum, round up to a multiple
of 15 minutes, and use at least 45 minutes. A job without measurements gets 120 minutes and a YAML
comment explaining the missing evidence. The SDK sample (`38567999606`, `38567990958`,
`38546428166`, `38534939095`, `38534930255`) gives `consumer-smoke` 33m35s (75-minute limit) and
`gateway-smoke` 9m19s (45-minute limit; the job is now `sdk-boundary`). Release runs `36659700651` (preview.1) and `32994864088`
(beta.1), including every page of matrix jobs, give `validate-release` 11m34s and `validate-consumer`
1m17s (45-minute limits). SDK task builds and package-feed preparation do not run tests.

The IDE workflow's latest five successful runs on any branch were Linux-only and peaked at 254s
(`49409504213`, `49409492298`, `49403969375`, `49403962088`, `49402319853`). The latest five
successful `main` runs covered all three OSes and peaked at 335s on macOS (`49150025334`,
with the other runs `49190633450`, `49184425008`, `49179425211`, `49149868537`). The rule gives
called IDE test jobs a 45-minute limit. Standalone runs keep 30 minutes.

### Release — `.github/workflows/release.yml`

**Choose the entry path in the release workflow.** The `release` event listens for `published`.
Manual runs use `workflow_dispatch`. Its Boolean inputs `extensions_only` and `promote` default
to `false`. The `dry_run` switch defaults to `true` and applies only to extensions-only runs.

| Entry | Packages | Editor previews |
| --- | --- | --- |
| Publish a GitHub Release tagged `v$(CohesionVersion)`, including the suffix | Validate and stage in GitHub Packages | Publish each preview from the verified release commit after its extension build and the IDE host tests pass |
| Dispatch on `main` with `extensions_only=true`, `release_tag` empty and `promote=false` | Skip the entire package pipeline | Resolve versions, run the IDE host tests and build, test and upload all seven VSIX files. Set `dry_run=false` to publish them too. |
| Dispatch from the default branch with a published `release_tag` and `extensions_only=false` | Revalidate and restage. Set `promote=true` for eligible nuget.org promotion. | Skip |

`release_tag` is optional in the form so the owner can ship editor previews between releases.
`prepare` requires the tag for every package dispatch. It rejects a tag or promotion flag on
an extensions-only run and rejects any ref except `refs/heads/main` on that path. It checks out
the dispatched SHA, verifies ancestry against `origin/main` and reads `Get-CohesionVersion.ps1`
at that commit. The extension path skips release matrix generation and `validate-release`,
which all package jobs depend on.

**Marketplace previews.** Before the first publication the owner must create both
`visual-studio-marketplace` and `visual-studio-code-marketplace` in repository **Settings →
Environments** and add required reviewers to each. GitHub can create unprotected environments
when it first sees their names. Deployment rules must allow `main` and release tags. Give
`assimalign/cohesion` access to the organization secret `VS_MARKETPLACE_TOKEN` for a publisher
account with Marketplace Manage access. Only the final publish steps receive and mask it.

After `prepare`, `resolve-marketplace` queries each public listing without credentials using
`scripts/modules/CohesionMarketplace.psm1`. Keep the major and minor of `$(CohesionVersion)`
and increment the largest published patch on that line for that listing, starting at zero.
For `11.0.0-preview.1`, a new VS listing gets `11.0.0`. If any VS Code platform already has
`11.0.9` as the highest patch, all six new targets get `11.0.10`. The job summary records both
numbers. A failed query stops the run. Real Marketplace runs share a concurrency group from
resolution through publication.

`build-visual-studio` and `build-visual-studio-code` call the existing extension workflows
with that commit and the respective version. `test-ide` calls `tooling-ide.yml` at the same
commit to build and test the three IDE projects on Ubuntu, Windows and macOS. All three
workflows keep their static `projects` matrices and run on GitHub-hosted runners for releases.
`scripts/Test-CohesionVsix.ps1` checks identity, version, preview flags and bundled hosts.
Dry runs include the same tests and upload the seven artifacts. Each publisher waits for its
extension build and `test-ide` to pass. After approval, it downloads and rechecks its archives
and queries availability again.

- `publish-visual-studio-preview` sends one Windows x64 and Arm64 VSIX to the Visual Studio
  Marketplace with the pinned, hash- and signature-verified `VsixPublisher.exe`.
- `publish-visual-studio-code` publishes one target at a time through the locked `vsce` with
  `--packagePath` and `--pre-release`. An already published target is skipped on retry.

**Package jobs.** The tag-based paths retain their package validation and promotion gates.

1. **prepare** — resolves the tag to a commit, proves it is reachable from `main`, validates the version against `Get-CohesionVersion.ps1`, and emits the validation matrix from `Get-ReleaseMatrix.ps1`. Fails fast, before the large build matrix runs. Every downstream job checks out **that commit**, not the tag, so a tag moved mid-run cannot publish something no job built.
2. **validate-release** — one leg per shipping package (Linux only; the per-area workflows run Windows and macOS on `main`), running the same `.github/actions/build` recipe at the release commit.
3. **pack-packages** — runs `Pack-Release.ps1`, asserts the inventory-derived package set and its metadata, writes the exact release count to `package-order.txt`, and uploads `_out/release/packages` as the `Assimalign.Cohesion.Packages` artifact.
4. **validate-consumer** — downloads that exact artifact and, on Ubuntu, Windows, and macOS, builds package-only SDK consumers, publishes them self-contained for the host RID, runs them, and asserts framework-analyzer generated output. It never repacks or publishes.
5. **publish-github-packages** — stages the consumer-validated artifact in GitHub Packages with `--skip-duplicate`. This is unconditional after a matching published release validates; the manual promotion path safely restages the same immutable version as a no-op.
6. **publish-nuget** — runs only on `workflow_dispatch` with `promote=true`, promotes the same artifact to nuget.org via OIDC (`NuGet/login`), and is routed through the `nuget-org` environment. That environment must be created with required reviewers; referencing its name does not configure protection. Only `-preview.` and `-rc.` versions are eligible; alpha/beta and stable versions stop at staging.

Both package publishers re-verify `checksums.sha256` before pushing.

**The NuGet release inventory is the contract.** `scripts/modules/CohesionPackaging.psm1` defines the library and resource packages, SDK families, framework families and RIDs that ship. The release validation matrix, the pack plan and `Install-Local.ps1`'s local feed all read this inventory.

A package ships only if **(1)** a per-area CI workflow builds it, **(2)** it is not `IsPackable=false`, and **(3)** it has at least one source file. `Assert-CohesionReleaseInventory` enforces all three in both directions — a package CI never built cannot ship, and a packable project CI does build cannot be silently omitted — plus three guards that the build itself cannot provide:

- **Dependency closure.** A public `CohesionProjectReference` becomes a `<dependency>` in the `.nuspec`. If the target is not itself shipped, the package publishes green and then restores to NU1101 for every consumer — permanently, since nuget.org unlists but never deletes. A name that resolves to no project at all is dropped silently by the reference resolver, so that case warns rather than fails.
- **No empty packages.** Three projects under `libraries/` currently compile to an empty assembly: the three Dns.Client transports (`Assert-CohesionReleaseInventory` prints the live set). They stay in CI, but the release publishes no standalone package for them; `$script:CohesionReleaseSourcelessPackage` is the deliberate opt-in for reserving such an id anyway.
- **No matrix blind spots.** Every packable project with source under `libraries/`, `resources/`, `sdks/`, `analyzers/`, `tooling/`, or `extensions/` must appear in a workflow's static `projects` matrix or have an exact-path entry with a non-empty reason in `$script:CohesionCiMatrixExclusion`. This catches a project omitted from both the inventory and CI, which the two-way set comparison cannot see. Existing gaps are recorded individually rather than hidden by path or name wildcards.

Note what (1) does *not* claim: 12 shipping entries have no tests csproj beside them, so "CI builds it" is the guarantee and "CI tests it" is true of most, not all.

Well over a third of the `src` csprojs under `libraries/` and `resources/` are scaffolded placeholders. That is why the inventory is curated rather than globbed, and why `Pack-Release.ps1` has no analog of `Install-Local.ps1`'s `-ContinueOnLibraryError`: a project that does not build does not ship.

**Packing is batched.** `Pack-Release.ps1` and `Install-Local.ps1` pack through `Invoke-CohesionPackBatch` in `CohesionPackaging.psm1`: one `dotnet restore` of a transient `.slnx`, then one `dotnet pack` of a transient traversal project that packs its projects in parallel. One `dotnet pack` per package re-evaluated and re-checked the shared closure for each of them: the SDK smoke's strict pack ran 59 at a median 10.5 s, for 11 to 27 minutes. `dotnet pack` runs on the traversal itself, so every project gets the global properties `dotnet pack <project>` passes. Packing does not go through the solution, because a solution build would build references outside it as Debug. A batch holds each project under one set of global properties, so runtime packs get one batch per RID. `Pack-Release.ps1` keeps the plan's kind order: libraries and targeting packs, then each RID's runtime packs, then the SDKs, which are cleaned first because their packages glob `$(OutDir)`. `Install-Local.ps1 -ContinueOnLibraryError` keeps one pack per library so a failure names its project.

`.github/workflows/release-inventory.yml` runs the same guard on every pull request and every push to `main` that touches a workflow, a repository script, the repository `Directory.Build.props`, or anything under a scanned project root, so a new project or its first source file is checked by the change that creates the drift rather than by a later release. After the pack, `Assert-CohesionPackageMetadata` opens every produced archive and fails unless the central NuGet icon actually landed — the icon is wired through an MSBuild import chain, and a project that falls out of that chain packs cleanly and silently unbranded.

Only per-area release-library matrices participate in the inventory equality check. The exact non-matrix workflow set is `release.yml`, `release-inventory.yml`, `analyzers.yml`, `sdk-smoke.yml`, `credential-guard.yml`, `ci-packages.yml`, `ci-packages-prune.yml`, and `schemas.yml`. Static project matrices in any workflow, including non-matrix workflows such as `analyzers.yml` and `sdk-smoke.yml`, still count for the repository-wide blind-spot check.

Every external `uses:` in `release.yml`, `extension-visualstudio.yml`, `extension-visualstudiocode.yml`,
`tooling-ide.yml`, `ci-packages.yml`, `ci-packages-prune.yml`, `schemas.yml`, `sdk-smoke.yml`, and
`.github/actions/build/action.yml` is pinned to a commit SHA with a **trailing** version comment.
A mutable tag could run attacker-controlled code with a publishing identity. Dependabot rewrites
the trailing comment when it bumps a SHA, and `.github/dependabot.yml` carries an entry for both directories.

### SDK consumer smoke — `.github/workflows/sdk-smoke.yml`

On pull requests and relevant pushes, a matrix (Linux, plus Windows and macOS on `main` or a manual `all-os` run) runs strict `Pack-Release.ps1 -SkipLibraries` for the host RID and packs the ordinary packages that the analyzer and ORM consumers use. The shared `scripts/sdks/Invoke-SdkConsumerSmoke.ps1` harness then materializes isolated base, Web, Database, analyzer-bearing, and ORM consumers against that feed. The base executables explicitly reference App; the analyzer references ObjectMapping as an ordinary package, and the ORM consumer references the ORM package of one database, whose generator arrives through the package of the ORM base. The harness builds, asserts generated source, publishes self-contained, runs each apphost, and asserts its output. The same job runs the framework closure tests, which check each area's member list against its project-graph closure.

A second pair of jobs, `sdk-boundary-packages` and `sdk-boundary`, packs the SDKs and runs the base and Database SDK package-boundary tests on each OS leg. The Gateway boundary test left with `Sdk.Gateway` (2026-11-18), and the generated-gateway publish, in-process, NativeAOT, and container smoke left with the generated surface (2026-10-31). Its permissions remain `contents: read`; artifact uploads are run-local test inputs, never package-feed publication.

`release.yml` repeats the same package-only consumer harness as `validate-consumer`, using the exact full release artifact, before staging or promotion. The former publishing overlap is resolved: nuget.org has one writer, `release.yml`. GitHub Packages has two, `release.yml` for release versions and `ci-packages.yml` for CI versions, and their versions cannot collide because a CI version extends the canonical version's predecessor. Neither replaces a published version.

### CI packages — `.github/workflows/ci-packages.yml`

Every push to `main` and every commit to an open same-repository pull request strictly packs the full release set with `Pack-Release.ps1` at the version `Get-CohesionCiPackageVersion` derives (`<predecessor>.ci.<run>` on `main`, `<predecessor>.pr.<pr>.<run>` for a pull request). The same package-only consumer harness then runs against that artifact on Linux, and the set is pushed to GitHub Packages only, SDKs last. It exists so downstream repositories (benchmarks, `cohesion-platforms`, `cohesion-examples`) can pin an exact build ahead of a release. It is not a release: there is no per-package validation matrix, no Windows or macOS consumer leg, no nuget.org path, and no canonical version. Fork pull requests and Dependabot-triggered runs publish nothing, and the workflow must never run on `pull_request_target`. A first attempt fails on an existing version rather than skipping it; only a re-run attempt passes `--skip-duplicate`. A newer pull request commit cancels a pack in progress, never a publish. `scripts/tests/CohesionReleasePolicy.Tests.ps1` pins this wiring and the version ordering. Version shape, consumer setup, and feed growth: [`docs/VERSIONING_RELEASE_POLICY.md`](../../docs/VERSIONING_RELEASE_POLICY.md), "CI packages".

`.github/workflows/ci-packages-prune.yml` is the only thing that deletes from the feed, and it deletes CI versions only: every build of a pull request the API reports closed, and every `main` build outside the newest 20 of its base. Selection is `Select-CohesionCiPackageVersionToPrune` in `CohesionPackaging.psm1`, which recognizes only the exact shapes `Get-CohesionCiPackageVersion` produces, so a release version is never selected; `CohesionPackageFeed.psm1` lists the release inventory's package ids (`GITHUB_TOKEN` cannot list an organization's packages) and deletes within the token's 1,000-requests-an-hour budget, deferring the rest to the next run. It runs on `pull_request_target` (closed), hourly, and as a default-dry-run dispatch. `pull_request_target` is deliberate there: it runs the default branch's copy, so the deletion logic is never the closing pull request's code, and no step checks out pull request code. That does not relax the rule for `ci-packages.yml`, which builds the code under review. Retention numbers, permissions (the repository's Admin role on each package), and rate-limit sizing are in the policy document, "Feed growth".

## File layout reference

```
libraries/App/
├── Assimalign.Cohesion.App.props          ← App kernel roots + producer defaults
├── Assimalign.Cohesion.App.targets        ← collection + manifest writer logic
├── Assimalign.Cohesion.App.Refs/
│   └── src/...Refs.csproj                 ← produces Assimalign.Cohesion.App.Ref
└── Assimalign.Cohesion.App.Runtime/
    ├── src/...Runtime.csproj              ← produces Assimalign.Cohesion.App.Runtime.<rid>
    └── tests/                             ← framework manifest tests (every framework)

resources/<Area>/
├── Assimalign.Cohesion.<Area>.Refs/
│   ├── Directory.Build.props              ← imports the Runtime sibling's member list
│   └── src/...Refs.csproj                 ← produces Assimalign.Cohesion.App.<Area>.Ref
└── Assimalign.Cohesion.<Area>.Runtime/
    ├── Directory.Build.props              ← App.<Area> member list (hand-curated)
    └── src/...Runtime.csproj              ← produces Assimalign.Cohesion.App.<Area>.Runtime.<rid>

sdks/
└── Assimalign.Cohesion.Sdk[.Domain]/
    ├── Sdk/Sdk.props                      ← what consumers see first
    ├── Sdk/Sdk.targets
    ├── Targets/Sdk.<Domain>.props         ← chained SDKs: per-domain build hooks
    ├── Targets/Sdk.<Domain>.targets
    └── Tasks/                             ← the task project, laid out like every other project
        ├── src/...Tasks.csproj            ← code-generation task DLL
        ├── tests/                         ← its tests, where the family has any
        └── docs/                          ← its OVERVIEW.md / DESIGN.md, where the family has any

sdks/Assimalign.Cohesion.Sdk/Targets/      ← base SDK only
├── ...Sdk.FrameworkReference.props        ← KnownFrameworkReference list (every framework)
├── ...Sdk.Common.props                    ← shared consumer build logic
├── ...Sdk.NameOnly.ProjectReference.targets ← resolves a project name written in ProjectReference
├── ...Sdk.StronglyTypedSettings.props / .targets
├── ...Sdk.ValueType.targets              ← generates partial value objects before CoreCompile
├── ...Sdk.Defaults.props                  ← SDK-owned consumer project defaults
├── ...Sdk.ProgramProject.targets          ← GetCohesionProgramProject: what fabric resource a project backs
├── ...Sdk.ProgramImage.targets            ← CohesionPublishProgramImage: publish one Linux program image
├── ...Sdk.FrameworkExtensions.targets     ← hides the shared framework's Microsoft.Extensions.*
└── ...Sdk.PinValidation.targets           ← SDK and platform version-pin validation

scripts/
├── build/
│   └── Test-CohesionSharedSource.ps1       ← shared-source module selection checks
├── modules/
│   ├── CohesionPackaging.psm1             ← THE release inventory + its drift guards
│   └── CohesionPackageFeed.psm1           ← GitHub Packages pruning for ci-packages-prune.yml
├── resources/
│   ├── Database/                         ← collation generation, SQL instrumentation, Database roadmap
│   └── Web/                              ← output-cache counter experiment
├── sdks/
│   └── Invoke-SdkConsumerSmoke.ps1        ← package-only build/publish/run harness
├── Pack-Release.ps1                       ← strict full or -SkipLibraries pack
├── Get-ReleaseMatrix.ps1                  ← release validation matrix (JSON) for release.yml
├── Install-Local.ps1                      ← dev loop: pack everything locally
├── Get-CohesionVersion.ps1                ← resolves $(CohesionVersion) for scripts + CI
└── New-CohesionDomainScaffold.ps1         ← scaffold a new SDK + Framework pair

.github/workflows/
├── sdk-smoke.yml                          ← publish-less three-OS SDK validation
├── ci-packages.yml                        ← CI-channel builds → GitHub Packages only
├── ci-packages-prune.yml                  ← deletes closed-PR and old main CI builds
└── release.yml                            ← sole release publisher + consumer gate

build/Targets/
├── Build.Branding.props                   ← package metadata + <PackageIcon>
└── Build.Packaging.targets                ← packs the icon into every packable project

assets/branding/nuget/
└── cohesion-nuget-mono-light-128.png      ← imported from the branding repo; see the README
```

## The SDK family layout

An SDK family is `sdks/Assimalign.Cohesion.Sdk[.Domain]/` holding `Sdk/`, `Targets/`, and `Tasks/`.
`Sdk/` and `Targets/` are **shipped content** — loose props/targets copied verbatim into the nupkg at
those same paths. `Tasks/` is an ordinary project folder: `Tasks/src/` holds the task csproj and its
sources, `Tasks/tests/` its tests, `Tasks/docs/` its documentation. That makes every SDK match the
`src/` + `tests/` + `docs/` shape used everywhere else in the repo.

The package layout is **not** the repo layout. Inside the nupkg, `Tasks/` contains the built
`*.Tasks.dll`, which is why `Targets/*.targets` reach it as `..\Tasks\<Name>.Tasks.dll` from
`Targets/`. Those `AssemblyFile` paths describe the package and must not be rewritten to follow a
repo-side folder move.

`sdks/Directory.Build.props` derives `$(CohesionSdkRootDirectory)` from the project's own location,
and `sdks/Directory.Build.targets` packs `Sdk/` and `Targets/` relative to **that**, scoped to the
packable Tasks project. Do not reintroduce `$(MSBuildProjectDirectory)\..`: it silently produced an
SDK package with no `Sdk/` or `Targets/` folder the moment a project changed depth, and a consumer
only discovers that at SDK-resolution time. Verify a layout change by packing and listing the
archive — `Sdk/`, `Targets/`, and `Tasks/*.dll` must all be present.

Adding a family through `New-CohesionDomainScaffold.ps1` emits this layout already; the release
inventory in `CohesionPackaging.psm1` and `Install-Local.ps1` both resolve
`sdks/<name>/Tasks/src/<name>.Tasks.csproj`.

## Architecture rules (hard constraints)

1. **Never hardcode a version in a chained `<Import Sdk>` element.** That syntax (`Sdk="X/version"`) is not honored on `<Import Sdk>`; only on `<Project Sdk>`. The consumer's `global.json` pins the version.
2. **Never put a framework's full content under one csproj.** Each Cohesion library is its own project under `libraries/` or `resources/`; the framework's Runtime project is purely a packaging shell whose `<CohesionProjectReference>` items come from its declarative member list (an area's Runtime `Directory.Build.props`; App's kernel roots in `App.props`).
3. **Never bypass the `$(CohesionVersion)` chain.** No per-project `<Version>` overrides. If a project needs a different version, that's a sign it should ship outside the framework, not inside it.
4. **`FrameworkList.xml` and `RuntimeList.xml` are build artifacts.** They're in `.gitignore`. The collection target in `App.targets` regenerates them on every pack; never edit them by hand.
5. **The base `Sdk` registers every framework's `KnownFrameworkReference`.** Adding the registration in a chained SDK (`Sdk.Web`, etc.) doesn't propagate to consumers using only the base SDK; everything goes through the base.
