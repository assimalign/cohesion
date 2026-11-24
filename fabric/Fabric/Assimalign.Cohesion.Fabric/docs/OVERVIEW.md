# Assimalign.Cohesion.Fabric

The fabric root: the contracts every part of the new application model shares. The
ResourceManager, the AppHost, each fabric area, each area's resource provider, and each platform
build on it.

## What it holds

| Group | Types |
| --- | --- |
| Identity | `ResourceId` (the address), `ResourceUid` (the identity, UUIDv7), `ResourceName`, `ResourceTypeName`, `PlatformName`, `ApiVersion` |
| Resource model | `ResourceEnvelope`, `ResourceMetadata`, `ResourceStatus`, `FabricCondition`, `ProvisioningState`, `ResourceVisibility`, `ManagedFieldsEntry` |
| References | `FabricRef`, `FabricValue<T>` |
| Faults | `FabricFault`, `FaultCode`, `FaultDisposition`, `PlatformDetail`, `PlatformEvent`, `IFabricFaultClassifier` |
| Validation | `FabricDiagnostic`, `FabricDiagnostics`, `FabricValidationContext` |
| Providers | `IFabricResourceProvider` and its inputs and results, `ResourceTypeAttribute`, `ResourceActionAttribute` |
| Platforms | `IFabricPlatform`, `FabricPlatform`, `IFabricPlatformBuilder`, `IFabricExtension`, `FabricExtension<THub>`, `FabricPlatformRegistration` |
| JSON | `FabricJsonContext`, `FabricRefJsonConverter`, `FabricStringValueJsonConverter` |
| Runner | `IFabricApplicationRunner`, `FabricApplicationRunner`, `FabricApplicationDefinition` |

## AppHost authoring

`CohesionApplication.CreateBuilder` takes the application name and target platforms.
`CohesionApplicationBuilder` exposes the environment and authorization sections and is the
receiver for the area and platform extensions. The root also supplies resource handles, project
markers, declaration and platform-block bases, typed values and references, and the provider
section templates `ResourceSection<TResource, TDeclaration>` and
`ProgramSection<TResource, TDeclaration>`. Both templates offer a declaration object and a
synchronous callback overload for `Add`. Concrete declarations make target-typed initializers
possible, the authoring exception to the interface-first convention.

`Role`, `PredefinedRole`, `CustomRole`, `RoleAssignment`, `Roles`, `Permission`, `Permissions`,
and `Principal` form the authorization vocabulary. `AddRoleDefinition` takes either a declaration
object or a description with an optional synchronous callback. It returns a custom role for
`AddRoleAssignment`, which takes a role and principal directly.

AppHost types use `Assimalign.Cohesion.Fabric.Providers` so a single import brings the referenced
packages' authoring extensions into scope under the
[namespace rule](../../../../.claude/rules/general-rules.md#every-project-pins-its-rootnamespace-and-code-declares-it).
Helpers such as `IResourceScope`, `DeclarationContext`, and `PlatformBlockHolder.SetPlatformBlock`
are public and hidden from IntelliSense for provider and platform authors. Runner registration is
also hidden and is for the SDK that hosts the AppHost.

Required members, typed project markers, and reference types let the compiler catch incomplete
initializers and incompatible inputs. A declaration call checks rules that depend on its values
or the application scope. `RunAsync` checks CLI arguments and pending declarations before handing
the definition to the root's runner. The default runner prints it.

## Dependencies

None outside the BCL. See [DESIGN.md](DESIGN.md) for the decisions and what is deliberately absent.
