# Assimalign.Cohesion.Fabric.InProcess Design

## Design intent

The in-process platform uses the same mechanism as Docker and Kubernetes, which keeps the
platform contract honest: if the in-process platform needs a back door, so will the others. It
replaces the old `ApplicationModel.Gateway.InProcess` and `ApplicationModel.Hosting.InProcess`
pair, which the removal deleted.

## What it registers

Configuring the platform registers its fault classifier and workload options reader. The reader
uses `FabricPlatformOptionsReader<InProcessWorkload>` to read `spec.platforms.inprocess`. The platform publishes its workload
capabilities as a static value for validation. The diagram shows the contract dependencies.

```mermaid
flowchart LR
    Platform["InProcessPlatform"] --> Classifier["InProcessFaultClassifier"]
    Platform --> Extension["InProcessWorkloadExtension"]
    Extension --> Block["InProcessWorkload"]
    Platform --> Capabilities["WorkloadCapabilities"]
```

## Decisions

- **Capabilities.** Programs only (images are Unsupported), one replica, no isolation; mounts,
  state, and probes are Emulated, so they need an environment policy that allows emulation.
  One-shot programs are Native.
- **Unknown reasons need a change.** The classifier maps an unknown reason to `PlatformError`
  with `NeedsChange`: in process there is no remote API whose failures clear by themselves, so
  retrying an unknown cause only loops.
- **Extension version 2026-12-01.** One block field, `contentRoot`. Unknown fields and unknown
  versions are refused.
- **One block for both paths.** `InProcessWorkload` replaces `InProcessWorkloadSettings`. It
  supports target-typed AppHost initialization and is the type read by the source-generated
  JSON context. The wire field can be omitted. An explicit null passed to the AppHost setter
  is refused.
- **One import for platform authoring.** `InProcessAppHostExtensions`, `InProcessSection`, and
  `InProcessWorkload` use `Assimalign.Cohesion.Fabric.Providers` so the platform target, section,
  and workload block are available with the builder. The runtime contracts keep the platform
  assembly's namespace under the
  [namespace rule](../../../../.claude/rules/general-rules.md#every-project-pins-its-rootnamespace-and-code-declares-it).
  The concrete section and block are the authoring exception to interface-first. The section
  supplies an area-extension receiver and the block supports `new() { ContentRoot = ... }`.
  The platform uses the public, IntelliSense-hidden Authoring hooks on `PlatformSection`,
  `IPlatformBlock`, and `PlatformBlockHolder` that are intended for platform authors.
- **Scope by composing the area verbs.** `app.InProcess` reuses each area's declaration-object
  and optional synchronous callback overloads and scopes their resources to in-process.
  The compiler refuses nested platform sections, reads of a write-only block, and direct
  blocks on predefined programs. The settable block attaches to a `WorkloadDeclaration`
  or a `WorkloadHatch`.
  Access to the section checks the application's targets. Duplicate blocks and declarations
  with a block for an unselected platform are refused on the declaration line.

## Stage 2B

Stage 2B adds area driver registration and an in-process `IWorkloadDriver<T>`. The driver
will invoke the program through the generated bridge. In stage 2A, platform registration
covers the classifier and extension. See the
[fabric root design](../../../Fabric/Assimalign.Cohesion.Fabric.ResourceModel/docs/DESIGN.md).

## Non-goals

No process isolation, no containers, no more than one replica.
