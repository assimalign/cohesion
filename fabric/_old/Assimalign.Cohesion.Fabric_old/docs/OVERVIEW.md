# Assimalign.Cohesion.Fabric.ResourceModel

The shared wire and runtime contracts for the application model. The Fabric root and the three
area ResourceModels reference this assembly directly. Providers, platforms, and the ResourceManager
build on its contracts.

## What it holds

| Group | Types |
| --- | --- |
| Identity | `ResourceId` (the address), `ResourceUid` (the identity, UUIDv7), `ResourceName`, `ResourceTypeName`, `PlatformName`, `ApiVersion` |
| Resource model | `ResourceEnvelope`, `ResourceMetadata`, `ResourceStatus`, `FabricCondition`, `ProvisioningState`, `ResourceVisibility`, `ManagedFieldsEntry` |
| References | `FabricRef`, `FabricValue<T>` |
| Faults | `FabricFault`, `FaultCode`, `FaultDisposition`, `PlatformDetail`, `PlatformEvent`, `IFabricFaultClassifier` |
| Validation | `FabricDiagnostic`, `FabricDiagnostics`, `ResourceValidationContext` |
| Providers | `IFabricResourceProvider`, `FabricResourceProvider`, `ResourceOperationContext`, `ResourceActionContext`, `ResourceActionResult`, `ResourceReconcileResult`, `ResourceReleaseResult`, `ResourcePlan`, `ResourcePlanChild`, `ResourceTypeAttribute`, `ResourceActionAttribute` |
| Platforms | `IFabricPlatform`, `FabricPlatform`, `IFabricDriver`, `IFabricPlatformRegistry`, `IFabricPlatformOptionsReader`, `FabricPlatformOptionsReader<TOptions>`, `FabricPlatformRegistration` |
| JSON | `FabricJsonContext`, `FabricRefJsonConverter`, `FabricStringValueJsonConverter` |

The [fabric project map](../../../README.md) shows the 11 projects that compose the fabric.

## Dependencies

None outside the BCL. See [DESIGN.md](DESIGN.md) for the decisions and what is deliberately absent.
