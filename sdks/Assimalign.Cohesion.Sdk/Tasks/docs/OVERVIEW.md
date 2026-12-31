# Assimalign.Cohesion.Sdk

`Assimalign.Cohesion.Sdk` is Cohesion's general-purpose base MSBuild SDK. It
chains to `Microsoft.NET.Sdk` and can be used for ordinary libraries and
executables.

## Project defaults

The base SDK supplies conditional defaults for every base and layered consumer:

| Property | Default |
| --- | --- |
| `OutputType` | `Library` (from `Microsoft.NET.Sdk`; area SDKs select `Exe`) |
| `TargetFramework` | `net11.0` |
| `LangVersion` | `Preview` |
| `EnablePreviewFeatures` | `true` |
| `ImplicitUsings` | `disable` |
| `Nullable` | `enable` |
| `IsAotCompatible` | `true` |
| `DisableTransitiveFrameworkReferenceDownloads` | `true` |

Every ordinary default is conditional on an empty value. Command-line global
properties are honored, and later assignments in a consumer project can
override the props-time values. Resource-area SDKs set a private marker before
the base import so the pre-.NET default is `OutputType=Exe`.

The base SDK registers every Cohesion framework but includes none implicitly.
An executable that uses the base SDK opts into the hosting kernel with an
explicit `FrameworkReference`; resource-area SDKs add the kernel and their area
framework unless `CohesionAutoIncludeAppFramework=false`. The kernel carries
Connections because every area hosting module depends on it.

## Base build tooling

The package owns these behaviors:

- strongly typed settings generation from `appconfig*.json`, enabled by
  `CohesionAppConfigClass`;
- value objects from `ValueType` items;
- `ProjectReference` items that name a project, resolved through `CohesionProjectReferences`;
- agreement validation for Cohesion SDK pins in the nearest `global.json`;
- Cohesion framework registration without an implicit framework reference;
- common language, target-framework, AOT, and build defaults.

Set `CohesionAppConfigClass` to name the generated root class. Without it,
the SDK generates no settings source. The generated types are public and
nullable-aware. They use `RootNamespace` unless you set `CohesionAppConfigNamespace`.
The root class provides an AOT-safe `Bind(IConfiguration)` method that reads
each configuration value explicitly.

## Value types

Add a `ValueType` item with a project-relative `Include`, `RuntimeType` and `Namespace`.
The filename supplies the type name. For example, `ValueObjects\OrderId.cs` with
`RuntimeType="Guid"` produces an `OrderId` with a `Guid` value, `New()` and `Empty`.
The SDK accepts `Int`, `Short`, `Long`, `UInt`, `UShort`, `ULong`, `Double`, `Decimal`,
`String` and `Guid`. No Cohesion framework reference is required.

`Kind` defaults to `Struct`. Set it to `Class` for a sealed class. `AccessModifier` defaults
to `None`, so another partial can set visibility. Both kinds provide a constructor,
`Value`, equality, ordering, display and a JSON converter for values and dictionary keys.
Non-string types support span parsing and formatting. Strings use ordinal comparison unless
you set `Comparison="OrdinalIgnoreCase"`.

The three switches default to `false`.

- `HasImplicitOperators` enables conversions in both directions.
- `HasIsValidMethod` makes construction validate the value and adds `TryCreate`. Implement
  `public static partial bool IsValid(T value, out string? message)` in the partial.
  Replace `T` with the runtime type and return an error message on failure.
- `HasCustomToString` leaves `ToString()` and `DebuggerDisplay` to your partial.
  JSON still uses the underlying value.

The SDK imports value types immediately after strongly typed settings. It generates sources
under `$(IntermediateOutputPath)Cohesion\ValueTypes\` before `CoreCompile`, including
design-time builds. Each `ValueType` supplies a project path for the SDK to link during
evaluation, while strongly typed settings have no such path and stay hidden.
For example, the project tree shows `OrderId.generated.cs` under `ValueObjects`.

Command-line `Clean` deletes the generated value types, including files from design-time
builds. Visual Studio regenerates the current items after `Clean` to keep IntelliSense
working. Removing the last item also removes its source on the next build.

## Name-only project references

List the solution's projects once, usually in `Directory.Build.props`, and then reference them by name.

```xml
<PropertyGroup>
    <CohesionProjectReferences>$(MSBuildThisFileDirectory)src\**\*.csproj</CohesionProjectReferences>
</PropertyGroup>
```

```xml
<ItemGroup>
    <ProjectReference Include="Orders.Contracts" />
</ItemGroup>
```

The name is the project's file name without its extension. References written as paths keep working.

## Program images

`CohesionPublishProgramImage` publishes a marked program project as a self-contained Linux
container in Release by default. Set `CohesionProgramImageConfiguration` to select another configuration.
The result is `repository:<tag>` for an engine load or archive and `registry/repository:<tag>` for a push.
The tag tracks the program's published files across builds, while a manifest digest can vary with the SDK's image bytes.
Use `CohesionProgramImageArchive` to write an archive without an engine. Set the .NET SDK's
`LocalRegistry` property to select the engine for a local load.

## SDK pin validation

During restore and build, the base SDK walks upward to the nearest `global.json`.
When present, COHSDK002 requires all recognized Cohesion SDK pins that are
present to use the same exact version string and requires the pinned .NET SDK to
be `11.0.100` or newer. Local identities such as
`10.0.0-preview.1.local` are valid when the pins agree. Consumers without a
`global.json` are unchanged. `CohesionSkipSdkPinCheck=true` is reserved for
tooling that must inspect a temporarily inconsistent tree.

## Diagnostics

| Code | Severity | Meaning |
| --- | --- | --- |
| COHSDK002 | Error | Cohesion SDK pins disagree, or the nearest pinned .NET SDK is invalid or too old. |
| COHVT001 | Error | Missing or unsupported `RuntimeType`, including `Ulid`. |
| COHVT002 | Error | Missing or blank `Namespace`. |
| COHVT003 | Error | `Kind` must be `Struct` or `Class`. |
| COHVT004 | Error | `AccessModifier` must be `Public`, `Internal` or `None`. |
| COHVT005 | Error | `HasImplicitOperators`, `HasIsValidMethod` or `HasCustomToString` must be `true` or `false`. |
| COHVT006 | Error | Only `String` accepts `Comparison`. Use `Ordinal` or `OrdinalIgnoreCase`. |
| COHVT007 | Error | `Include` is rooted or escapes the project or output directory. |

See [DESIGN.md](./DESIGN.md) for import ordering and implementation contracts.
