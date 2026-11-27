# Assimalign.Cohesion.Fabric.Workloads.ResourceModel Design

## Design intent

Fabric.Workloads.ResourceModel defines the portable desired state and the contract a platform implements to
run it. Typed platform options in `spec.platforms.<platform>` carry platform-specific settings.

## Family map

The Workloads provider references Fabric.Workloads.ResourceModel, which depends on Fabric.ResourceModel.
InProcess also references this model for its workload capability profile and options registration.

```mermaid
flowchart LR
    Area["Assimalign.Cohesion.Fabric.Workloads.ResourceProvider"] --> Model["Assimalign.Cohesion.Fabric.Workloads.ResourceModel"]
    InProcess["Fabric.InProcess"] --> Model
    Model --> FabricModel["Assimalign.Cohesion.Fabric.ResourceModel"]
```

## Decisions

- Capability checks report unsupported fields as errors and allow emulation according to environment
  policy. Drivers validate the proposed state, preflight it against the live platform, and reconcile
  it into a `WorkloadObservation`. `WorkloadCapabilities` stores field support in `WorkloadSupport`
  and `WorkloadSupportLevel` and exposes its `WorkloadIsolation` enum through the `isolation` JSON key.
- Mounts use `FabricRef` to address volumes. The source factories select one program or image.
  Capability checks report `WorkloadSourceAmbiguous` if JSON yields both or neither.
- `WorkloadSpec` can gain fields as drivers adopt them. The small driver contract is shared
  across platforms. Drivers own revision and workload-hash decisions.
- `WorkloadPort` and `WorkloadPortProtocol` describe listening ports without a dependency on
  Fabric.Programs. Port validation keeps the same name grammar and number range. JSON keeps the
  `port` key, uses `Tcp` and `Udp`, and omits the default protocol. AppHosts use
  Fabric.Programs' `ProgramPort` and `PortProtocol`.

## Driver registration

Fabric.Workloads.ResourceModel owns `IWorkloadDriver<TExtension>`. It implements `IFabricDriver` and
identifies `Cohesion.Workloads/workloads`. Platforms register their implementation with
`IFabricPlatformRegistry.AddDriver<IWorkloadDriver<TExtension>>(driver)`. Callers can require
`WorkloadResourceTypes.Workloads` when creating the platform registration and then use `TryGetDriver`
to retrieve the driver. See the [shared registration contract](../../../Core/Assimalign.Cohesion.Fabric.ResourceModel/docs/DESIGN.md#area-driver-registration).

`WorkloadSource.Tier` holds the optional program tier at `spec.source.tier`. When the tier is omitted,
the generated bridge selects the program's primary entry.

## AOT posture

`WorkloadsJsonContext` uses source-generated serialization and rejects unknown properties. The
shared model supplies closed converters for structural reference values.
