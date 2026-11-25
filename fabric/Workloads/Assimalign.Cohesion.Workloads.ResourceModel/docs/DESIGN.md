# Assimalign.Cohesion.Workloads.ResourceModel Design

## Design intent

Workloads.ResourceModel defines the portable desired state and the contract a platform implements to
run it. Typed platform blocks in `spec.platforms.<platform>` carry platform-specific settings.

## Family map

The Workloads AppHost project references Workloads.ResourceModel, which depends on Fabric.ResourceModel.
The diagram shows the contract references within this family.

```mermaid
flowchart LR
    Area["Assimalign.Cohesion.Workloads"] --> Model["Assimalign.Cohesion.Workloads.ResourceModel"]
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
- `WorkloadPortSpec` and `WorkloadPortProtocol` describe listening ports without a dependency on
  Fabric.Programs. Port validation keeps the same name grammar and number range. JSON keeps the
  `port` key, uses `Tcp` and `Udp`, and omits the default protocol. AppHosts use
  Fabric.Programs' `WorkloadPort` and `PortProtocol`.

## AOT posture

`WorkloadsJsonContext` uses source-generated serialization and rejects unknown properties. The
shared model supplies closed converters for structural reference values.
