# Assimalign.Cohesion.Fabric.ResourceModel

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
| Validation | `FabricDiagnostic`, `FabricDiagnostics`, `ResourceValidationContext` |
| Providers | `IFabricResourceProvider`, `FabricResourceProvider`, `ResourceOperationContext`, `ResourceActionContext`, `ResourceActionResult`, `ResourceReconcileResult`, `ResourceReleaseResult`, `ResourcePlan`, `ResourcePlanChild`, `ResourceTypeAttribute`, `ResourceActionAttribute` |
| Platforms | `IFabricPlatform`, `FabricPlatform`, `IFabricPlatformRegistry`, `IFabricPlatformOptionsReader`, `FabricPlatformOptionsReader<TOptions>`, `FabricPlatformRegistration` |
| JSON | `FabricJsonContext`, `FabricRefJsonConverter`, `FabricStringValueJsonConverter` |

The [fabric project map](../../../README.md) links to AppHost authoring, programs, and hosting.

## Dependencies

None outside the BCL. See [DESIGN.md](DESIGN.md) for the decisions and what is deliberately absent.
