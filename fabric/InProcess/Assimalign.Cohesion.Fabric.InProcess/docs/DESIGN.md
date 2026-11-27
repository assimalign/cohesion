# Assimalign.Cohesion.Fabric.InProcess Design

## Design intent

The in-process platform uses the same mechanism as Docker and Kubernetes, which keeps the
platform contract honest: if the in-process platform needs a back door, so will the others. It
replaces the old `ApplicationModel.Gateway.InProcess` and `ApplicationModel.Hosting.InProcess`
pair, which the removal deleted.

## What it registers

Configuring the platform registers its fault classifier and workload options reader. The reader
uses `FabricPlatformOptionsReader<InProcessWorkloadOptions>` to read `spec.platforms.inprocess`.
The platform publishes its workload capabilities as a static value for validation.

## Family map

InProcess references all three area providers for AppHost composition. It references
Fabric.Workloads.ResourceModel directly for workload capabilities and the workload resource type.

```mermaid
flowchart LR
    Platform["Fabric.InProcess"] --> Workloads["Fabric.Workloads.ResourceProvider"]
    Platform --> Networking["Fabric.Networking.ResourceProvider"]
    Platform --> Storage["Fabric.Storage.ResourceProvider"]
    Platform --> Model["Fabric.Workloads.ResourceModel"]
```

## Decisions

- **Capabilities.** Programs only (images are Unsupported), one replica, no isolation; mounts,
  state, and probes are Emulated, so they need an environment policy that allows emulation.
  One-shot programs are Native.
- **Unknown reasons need a change.** The classifier maps an unknown reason to `PlatformError`
  with `NeedsChange`: in process there is no remote API whose failures clear by themselves, so
  retrying an unknown cause only loops.
- **Extension version 2026-12-01.** One options field, `contentRoot`. Unknown fields and unknown
  versions are refused.
- **Shared options type.** `InProcessWorkloadOptions` supports target-typed AppHost initialization,
  and the source-generated JSON context reads the same type. The wire field can be omitted. An explicit null passed to the AppHost setter
  is refused.
- **Platform AppHost types.** `InProcessFabricApplicationExtensions`, `InProcessSection`, and
  `InProcessWorkloadOptions` use `Assimalign.Cohesion.Fabric.Providers` so the platform target, section,
  and workload options are available through the Providers import. The runtime contracts keep the platform
  assembly's namespace under the
  [namespace rule](../../../../.claude/rules/general-rules.md#every-project-pins-its-rootnamespace-and-code-declares-it).
  The concrete section and options are the declaration exceptions to interface-first. The section
  supplies an area-extension receiver and the options support `new() { ContentRoot = ... }`.
  Platform packages publish targets using `FabricApplicationTarget.Create`, derive their
  sections from `FabricApplicationTargetSection`, and attach `IPlatformOptions` blocks using
  `IPlatformOptionsCollection.SetPlatformOptions`.
- **Target in-process by composing the area verbs.** `app.InProcess` reuses each area's declaration-object
  and optional synchronous callback overloads and targets their resources to in-process.
  Nested target sections, reads of write-only options, and options assigned directly to a program
  declaration produce ordinary compiler errors. A fabric analyzer will restore the tailored messages.
  The settable options attach to a `WorkloadDeclaration` or a `WorkloadHatch`.
  Access to the section checks the application's targets. Duplicate options and options for an unselected target are refused on the declaration line.

## Stage 2B

Stage 2B adds area driver registration and an in-process `IWorkloadDriver<T>`. The driver
will invoke the program through the generated bridge. In stage 2A, platform registration
covers the classifier and extension. See the
[fabric root design](../../../Core/Assimalign.Cohesion.Fabric.ResourceModel/docs/DESIGN.md).

## Non-goals

No process isolation, no containers, no more than one replica.
