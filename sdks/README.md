## Cohesion SDKs

Cohesion ships one MSBuild SDK per resource area. They chain through a common base
(`Assimalign.Cohesion.Sdk`), which itself chains through `Microsoft.NET.Sdk`.
Pick the SDK that matches what you're building:

| SDK | Use when… |
| --- | --- |
| `Assimalign.Cohesion.Sdk`          | Cohesion library, or an explicitly configured executable with no resource-area behavior. |
| `Assimalign.Cohesion.Sdk.Web`      | HTTP / web-surface application. [Design and NativeAOT diagnostics](Assimalign.Cohesion.Sdk.Web/Tasks/docs/DESIGN.md). |
| `Assimalign.Cohesion.Sdk.Database` | Database-resident application (migrations, seeded schemas, etc.). |

Every resource area under `resources/` has a matching SDK (`Sdk.ApiManager`,
`Sdk.ConfigurationStore`, `Sdk.EventHub`, …).

## Consumption

The base SDK can be pinned inline:

```xml
<Project Sdk="Assimalign.Cohesion.Sdk/11.0.0-preview.1">
</Project>
```

The base SDK follows `Microsoft.NET.Sdk` and defaults `OutputType` to `Library`.
Every resource-area SDK marks itself before importing the base props, which selects
the base file's pre-.NET `OutputType=Exe` default; a consumer's `OutputType` in its
project body still wins. All of them supply `TargetFramework=net11.0`,
`LangVersion=Preview`, `EnablePreviewFeatures=true`, `ImplicitUsings=disable`,
`Nullable=enable`, and `IsAotCompatible=true`. Defaults are conditional on empty
values, so `-p:` properties and later consumer assignments are honored. Resource
executables do not multi-target, and a language-version override also requires
overriding `EnablePreviewFeatures`. See the base SDK's
[project defaults](./Assimalign.Cohesion.Sdk/Tasks/docs/DESIGN.md#project-defaults-and-evaluation)
for import ordering and override constraints.

Layered Cohesion SDKs import the base SDK without an inline version. Pin the
selected SDK and `Assimalign.Cohesion.Sdk` in `global.json`. For example, a Web project pins:

```json
{
    "sdk": {
        "version": "11.0.100",
        "rollForward": "latestFeature"
    },
    "msbuild-sdks": {
        "Assimalign.Cohesion.Sdk":     "11.0.0-preview.1",
        "Assimalign.Cohesion.Sdk.Web": "11.0.0-preview.1"
    }
}
```

The SDK is resolved by NuGet's built-in MSBuild SDK resolver — the same machinery
that handles `Microsoft.NET.Sdk.Web`, `Microsoft.NET.Sdk.Worker`, etc. Works in
Visual Studio, Rider, the dotnet CLI, and any other MSBuild client with no
installer, no admin rights, and no custom resolver.

The base SDK validates the nearest `global.json` during restore and build. Every
present Cohesion SDK pin must use one exact version string and the pinned .NET
SDK must be `11.0.100` or newer; disagreement reports COHSDK002. This is exact
agreement among the pins, so the local identity `11.0.0-preview.1.local` is valid
when used consistently. Consumers without a `global.json` are unaffected. The
`CohesionSkipSdkPinCheck=true` escape is reserved for tooling that must inspect a
temporarily inconsistent tree.

## Strongly typed settings

Set `CohesionAppConfigClass` to generate strongly typed settings from the
project's `appconfig*.json` files. For example, this project generates an
`AppConfig` class in the `Catalog.Configuration` namespace.

```xml
<PropertyGroup>
    <CohesionAppConfigClass>AppConfig</CohesionAppConfigClass>
    <CohesionAppConfigNamespace>Catalog.Configuration</CohesionAppConfigNamespace>
</PropertyGroup>
```

The namespace defaults to `RootNamespace`. Without `CohesionAppConfigClass`,
the SDK generates and compiles no settings source. The generated root and
nested types are public. The root type includes an AOT-safe
`Bind(Assimalign.Cohesion.Configuration.IConfiguration)` method that reads
each member explicitly without reflection. See the base
SDK [overview](./Assimalign.Cohesion.Sdk/Tasks/docs/OVERVIEW.md) and
[design](./Assimalign.Cohesion.Sdk/Tasks/docs/DESIGN.md).

## Value types

Use `ValueType` to wrap a .NET value without adding a framework reference. The filename
sets the type name. Add a handwritten partial at that path only if you need one.

```xml
<ItemGroup>
    <ValueType Include="ValueObjects\ProductCode.cs" RuntimeType="String"
               Namespace="Catalog" AccessModifier="Public" Comparison="OrdinalIgnoreCase" />
</ItemGroup>
```

| Metadata | Meaning or values | Default |
| --- | --- | --- |
| `Include` | Relative path inside the project | Required |
| `RuntimeType` | `Int`, `Short`, `Long`, `UInt`, `UShort`, `ULong`, `Double`, `Decimal`, `String`, `Guid` | Required |
| `Namespace` | C# namespace | Required |
| `Kind` | `Struct` or `Class` | `Struct` |
| `AccessModifier` | `Public`, `Internal` or `None` | `None` leaves visibility to the partial |
| `HasImplicitOperators` | Set `true` for conversions in both directions | `false` |
| `HasIsValidMethod` | Set `true` and implement `IsValid` to enable validation and `TryCreate` | `false` |
| `HasCustomToString` | Set `true` to supply `ToString()` and `DebuggerDisplay` in the partial | `false` |
| `Comparison` | `Ordinal` or `OrdinalIgnoreCase` for strings only | `Ordinal` |

The SDK generates a readonly partial struct or sealed partial class with a constructor,
`Value`, equality, ordering, `ToString()` and a JSON converter. Non-string types also
support parsing and formatting. `Guid` wrappers add `New()` and `Empty`.

The project tree shows the generated file in the folder from `Include`, here
`ValueObjects\ProductCode.generated.cs`. Command-line `Clean` deletes the generated files,
and Visual Studio regenerates the current ones after `Clean` for IntelliSense.

## Framework reference policy and the App hosting kernel

The base SDK includes no framework reference by default. It is a library SDK with
additional Cohesion build tooling for strongly typed settings, value types, name-only references,
pin validation, language/AOT defaults, and the complete framework registration
table. A base-SDK executable opts into the hosting kernel explicitly:

```xml
<PropertyGroup>
    <OutputType>Exe</OutputType>
</PropertyGroup>
<ItemGroup>
    <FrameworkReference Include="Assimalign.Cohesion.App" />
</ItemGroup>
```

Each of the 18 resource-area SDKs defaults to executable output and implicitly
includes both `Assimalign.Cohesion.App` and `Assimalign.Cohesion.App.<Area>` under
the same `CohesionAutoIncludeAppFramework` switch.

`Assimalign.Cohesion.App` is the hosting kernel, not the general library catalog.
Its single root list names Hosting, Connections and its StreamAbort, StreamLimits, and Tls
siblings, the CommandLine, EnvironmentVariables, FileSystem, and Json configuration providers,
Logging.Console, Logging.EventSource, OpenTelemetry, DependencyInjection, and FileSystem.Physical.
Every area hosting module depends on Connections, so the shared kernel carries it once. The
pack manifest is derived from their transitive Assimalign project-reference closure
plus the App umbrella assembly. Libraries outside that closure remain ordinary
NuGet packages and are referenced when used. The framework reference resolves — via the
`KnownFrameworkReference` registration
in [Targets/Assimalign.Cohesion.Sdk.FrameworkReference.props](./Assimalign.Cohesion.Sdk/Targets/Assimalign.Cohesion.Sdk.FrameworkReference.props) —
to two NuGet packages:

| Package | What it contains | When restored |
| --- | --- | --- |
| `Assimalign.Cohesion.App.Ref` | Reference assemblies (`ref/<tfm>/`) + `data/FrameworkList.xml` | Compile time |
| `Assimalign.Cohesion.App.Runtime.<rid>` | Implementation assemblies (`runtimes/<rid>/lib/<tfm>/`) + `data/RuntimeList.xml` | Publish time (when self-contained) |

This is the same targeting-pack/runtime-pack shape Microsoft uses for
`Microsoft.AspNetCore.App.Ref` / `.Runtime.<rid>` and gives the trimmer a
recognizable framework boundary.

### Opting out / pinning independently

```xml
<PropertyGroup>
    <!-- On a resource-area SDK, skip both implicit FrameworkReferences. The
         registrations stay, so explicit <FrameworkReference> items still work. -->
    <CohesionAutoIncludeAppFramework>false</CohesionAutoIncludeAppFramework>

    <!-- Pin the App framework to a version different from the SDK's. -->
    <CohesionAppFrameworkVersion>11.0.1</CohesionAppFrameworkVersion>
</PropertyGroup>
```

## Program projects

A project that backs a fabric resource says so with one property, `CohesionProgramResourceType`, the
metadata name of the resource's type. The base SDK sets no default. `Assimalign.Cohesion.Sdk.Web` sets it
to `Assimalign.Cohesion.Fabric.Web.WebResource`, so a project built with the Web SDK is a Web program
without writing anything. A project that references it and uses `Assimalign.Cohesion.Fabric.Programs`
gets a generated type, `Projects.<project name>`, to pass to `builder.Web.AddProject<...>`. The base
SDK's `GetCohesionProgramProject` target is what the referencing build calls
([Targets/Assimalign.Cohesion.Sdk.ProgramProject.targets](./Assimalign.Cohesion.Sdk/Targets/Assimalign.Cohesion.Sdk.ProgramProject.targets)).

## Local development loop

The repo's `nuget.config` maps `Assimalign.Cohesion.*` packages to an in-tree
feed at `_out/packages/`. The full chain (SDK resolution → framework reference
→ targeting pack → runtime pack) is exercised end-to-end with a single command:

```powershell
pwsh scripts\Install-Local.ps1
```

What that runs:

1. `dotnet build` on the Cohesion build tasks (prerequisite for code generation).
2. `dotnet pack` each SDK project → `Assimalign.Cohesion.Sdk[.*].nupkg`.
3. `dotnet pack -p:RuntimeIdentifier=<rid>` on every framework's Runtime project
   once per requested RID → `Assimalign.Cohesion.App[.*].Runtime.<rid>.nupkg`.
4. `dotnet pack` every framework's Refs project (which depends on Runtime, so the
   ref assemblies are there to collect) → `Assimalign.Cohesion.App[.*].Ref.nupkg`.

Every package lands in `_out/packages/`. Any consumer csproj under the repo (or a
sibling repo whose `nuget.config` points back here) then resolves the whole chain —
SDK, targeting pack, runtime pack — against the local feed. No registration step,
no admin.

Iteration shortcuts:

- `Install-Local.ps1 -SkipSdks` — re-pack the framework only.
- `Install-Local.ps1 -SkipFramework` — re-pack the SDKs only.
- `Install-Local.ps1 -Rids 'win-x64','linux-x64','osx-arm64'` — cross-RID runtime packs.

The script prunes cached package extracts under `~/.nuget/packages/` for the
same versions before packing, so same-version repacks always pick up fresh
content. No need to manually clear NuGet caches between iterations.

The SDK package tests need this feed. Set `COHESION_SDK_TEST_PACKAGE_VERSION` to the
local version printed by the script. To test a separately packed SDK, point
`COHESION_SDK_TEST_FEED` at its directory. Framework packs still come from `_out/packages/`.
