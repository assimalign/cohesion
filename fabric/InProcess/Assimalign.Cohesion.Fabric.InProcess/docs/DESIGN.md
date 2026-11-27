# Assimalign.Cohesion.Fabric.InProcess Design

## Design intent

The in-process platform uses the same mechanism as Docker and Kubernetes, which keeps the
platform contract honest: if the in-process platform needs a back door, so will the others. It
replaces the old `ApplicationModel.Gateway.InProcess` and `ApplicationModel.Hosting.InProcess`
pair, which the removal deleted.

## What it registers

Configuring the platform registers its fault classifier, workload options reader, and workload driver. The reader
uses `FabricPlatformOptionsReader<InProcessWorkloadOptions>` to read `spec.platforms.inprocess`.
The platform publishes its workload capabilities as a static value for validation.

## Family map

InProcess references all three area providers for AppHost composition. It references
Fabric.Workloads.ResourceModel directly for the workload driver contract, capabilities, and resource type. It references Core for the runtime scope.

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
- **Options version 2026-12-01.** One options field, `contentRoot`. Unknown fields and unknown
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

## Workload lifecycle

Through the Fabric.ResourceModel registry, the platform registers `IWorkloadDriver<InProcessWorkloadOptions>` for `Cohesion.Workloads/workloads`.
The application supplies generated bridge method groups when constructing the platform. The driver
looks up `spec.source.program` in that map and passes the optional `spec.source.tier` to the bridge.

```mermaid
stateDiagram-v2
    [*] --> Stopped
    Stopped --> Running: Reconcile one replica
    Stopped --> [*]: Release
    Stopped --> Failed: Program binding missing
    Running --> Running: Observe the same generation
    Running --> Stopping: Reconcile zero replicas, replace, or release
    Running --> Exited: One-shot program completes successfully
    Running --> Failed: Entry throws or exits unexpectedly
    Stopping --> Exited: Program returns zero
    Stopping --> Failed: Entry throws or returns a nonzero code
    Exited --> Running: Reconcile a newer generation with one replica
    Failed --> Running: Reconcile a newer generation with one replica
    Exited --> [*]: Release
    Failed --> [*]: Release
```

One task per resource UID runs the bridge under an `AppEnvironmentScope`. The scope provides
the platform name, full resource ID, optional tier, and a revision derived from the resource
generation. The program receives shutdown through the scope's cancellation token.

Reconcile publishes `status` and, once the program returns, `exitCode` under
`platform.inprocess`. A newer generation waits for the old task to exit before the driver
starts its replacement. Reconcile retains the terminal observation for the same generation and
ignores stale generations after a scale-to-zero request.
Release requests the same shutdown, requeues while the task drains, and removes the tracked run
after it ends. The classifier maps a missing program binding to `ConfigInvalid` and entry
failures to `WorkloadCrashing`.

## Non-goals

No process isolation, no containers, no more than one replica.
