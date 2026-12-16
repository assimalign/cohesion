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
- name-only `CohesionProjectReference` resolution;
- agreement validation for Cohesion SDK pins in the nearest `global.json`;
- Cohesion framework registration without an implicit framework reference;
- common language, target-framework, AOT, and build defaults.

Set `CohesionAppConfigClass` to name the generated root class. Without it,
the SDK generates no settings source. The generated types are public and
nullable-aware. They use `RootNamespace` unless you set `CohesionAppConfigNamespace`.
The root class provides an AOT-safe `Bind(IConfiguration)` method that reads
each configuration value explicitly.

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

See [DESIGN.md](./DESIGN.md) for import ordering and implementation contracts.
