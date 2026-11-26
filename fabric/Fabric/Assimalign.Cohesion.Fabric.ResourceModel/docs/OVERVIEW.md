# Assimalign.Cohesion.Fabric.ResourceModel

The shared contracts for the application model. The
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

The [fabric project map](../../../README.md) links to the Fabric root, Programs, and Hosting.

## Dependencies

None outside the BCL. See [DESIGN.md](DESIGN.md) for the decisions and what is deliberately absent.
