# Assimalign.Cohesion.Fabric.Workloads Design

## Design intent

Fabric.Workloads defines the portable desired state of a workload. A platform realizes it through
a `WorkloadResourceProvider` from Fabric.ResourceManager.Workloads.

## Family map

Fabric.ResourceManager.Workloads references Fabric.Workloads, which depends on Fabric and Fabric.Programs.

```mermaid
flowchart LR
    Area["Assimalign.Cohesion.Fabric.ResourceManager.Workloads"] --> Model["Assimalign.Cohesion.Fabric.Workloads"]
    Model --> FabricModel["Assimalign.Cohesion.Fabric"]
    Model --> Programs["Assimalign.Cohesion.Fabric.Programs"]
```

## The resource

`WorkloadResource` derives from `Resource<WorkloadResourceProperties>` and has category `cohesion.workloads/workload`.
The generated catalog registers the Workload JSON converter for both manifest and standalone resource documents.
One type covers image and program workloads (decided 2026-12-08). The desired state uses `Image` for a standalone image or `Program` for a program backed by a
project or a published image. `Source` includes the program name and tier when available and exposes the
published image to the platform.

The properties are `Image`, `Program`, `Tier`, `Replicas` (default 1), `Ports`, `Settings`
(ordinal keys), `Stateful`, `OneShot`, `Mounts`, `Readiness` and `Identity`. The collections are
created with the properties and cannot be replaced. `WorkloadPort` and `WorkloadMount` check
their values in their constructors and throw, and `WorkloadSource` checks its inputs in its
factory methods. `WorkloadProbe` checks nothing, and no rule of the definition covers it: a probe
whose port names no declared port is not reported.

## Decisions

- **Rules run at admission, not at construction** (decided 2026-12-08).
  `WorkloadResource.ValidateAsync` reports each broken rule as an error diagnostic.
  `WorkloadsModelSection` only records prerequisites: each mounted volume and each local resource
  whose output a setting reads. A setting contributes a local prerequisite when its address uses the workload's
  owning tenant or application scope.
- **Resource Manager patches can replace declared properties with getters and setters.** Values use the same
  fields and formats as the resource document. A patch can clear a nullable property with an explicit `null`.
  The resource document carries the get-only `Ports`, `Settings`, and `Mounts` collections.

| Code | Path | Rule |
| --- | --- | --- |
| `WorkloadSourceRequired` | none | An image, or a program with a project path, assembly name or published image |
| `WorkloadSourceAmbiguous` | none | A standalone `Image` conflicts with a program that names a project path, assembly name or published image |
| `WorkloadTierRequiresProgram` | `tier` | A tier is not blank and needs a program |
| `WorkloadReplicasInvalid` | `replicas` | Zero or more replicas |
| `WorkloadStatefulReplicasInvalid` | `replicas` | A stateful workload runs at most one replica |
| `WorkloadMountRequiresStateful` | `mounts` | Only a stateful workload mounts volumes |
| `WorkloadMountPathDuplicate` | `mounts[i].path` | One volume per mount path |

## The document

```json
{
  "program": { "projectPath": "Jobs/Jobs.csproj", "assemblyName": "Test.Jobs" },
  "tier": "batch",
  "replicas": 1,
  "ports": [{ "name": "http", "number": 8080, "protocol": "Tcp" }],
  "settings": { "Label": "jobs", "Upstream": { "$ref": "tenants/test/applications/catalog/providers/cohesion.storage/volume/resources/data", "output": "url" } },
  "stateful": true,
  "oneShot": false,
  "mounts": [{ "volume": "cohesion.storage/volume/data", "path": "/data" }],
  "readiness": { "port": "http", "path": "/ready", "period": "00:00:10" },
  "identity": "cohesion.identity/identity/worker"
}
```

A standalone image workload writes `"image": "example.com/jobs:1"` in place of `program` and `tier`.
A program's published image is written inside `program` when set. The
probe period is a time span in the invariant `c` format. Enumerations travel by name. A setting is
a plain string when it is a literal and a reference object when it is an output. Read accepts
both or neither of `image` and `program` and leaves that to the definition. An unknown property, a
missing required field (a port's `name` or `number`, a mount's `volume` or `path`, the probe's
`port` or `path`) or a malformed value makes the serializer refuse the document with an
`JsonException` that names the field.
