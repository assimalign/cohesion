# Assimalign.Cohesion.SourceGeneration.Fabric Design

## Design intent

Fabric declarations are write-only authoring inputs. The compiler rejects unsupported spellings
after the removal of the diagnostic-only members. `FabricAuthoringAnalyzer` preserves the guidance
from those members as four error diagnostics without changing the runtime assemblies.

```mermaid
flowchart LR
    Fabric["Fabric and provider authoring types"] --> Compilation["AppHost compilation"]
    AppHost["AppHost source"] --> Compilation
    Compilation --> Compiler["C# diagnostics"]
    Compilation --> Analyzer["Fabric authoring analyzer"]
    Analyzer --> Refusals["COHFAB101 through COHFAB104"]
```

## Matching

- `COHFAB101` uses Roslyn property symbols, including setter-only extension properties. It reports
  reads, read-modify-write operations and nested initializers. The map indexer has its own message.
- `COHFAB102` uses the context's destination type to distinguish Fabric collections from ordinary C#
  collections. It checks `DeclarationList<T>`, `DeclarationMap<T>`, and `Settings` by type identity.
  The design copy's `PodTemplatePatches` relies on the compiler for bracket syntax.
- `COHFAB103` and `COHFAB104` check syntax and the receiver type when a member fails to bind. They
  match only receiver types fabric owns. Nested section checks cover `InProcess`, `Kubernetes`,
  `Docker`, and other provider `<Name>Section` types that derive from `FabricApplicationTargetSection`.

Refusals are located on the member name when the syntax has one, on the bracketed indexer for a
map entry, or on the value expression for standalone collection mistakes.

## Moves with its owner

Two refusal messages are not reported here because the receiver types belong outside fabric. Each
message ships with the package that owns its type once that type exists there; the mechanism is
not decided. Until then the compiler's own error stands for these spellings.

- `AddExposure` on the Kubernetes platform section, owned by the Kubernetes platform package in
  `cohesion-platforms`: "An exposure is a portable type: write app.Networking.AddExposure(name, new() { ... }), or app.Kubernetes.Networking.AddExposure(name, new() { ... }) for Kubernetes only."
- `Database` written directly on an IdentityHub declaration, owned by the IdentityHub area: "A hub names its database inside its Store block: write Store = new() { Database = ... } with what app.Database.Add returned. A hub that names no database gets a private one."

## Delivery and tests

The analyzer inherits `netstandard2.0` from `analyzers/Directory.Build.props` and has no runtime
Fabric references. It has no package of its own. The Fabric AppHost authoring surface has no SDK
framework delivery in this step.

Analyzer tests exercise Roslyn with a minimal model of the authoring types. The Fabric consumer
compilation tests run the same analyzer against real Fabric assemblies and check the compiler and
analyzer diagnostics together. CI builds the analyzer in the `analyzers.yml` matrix and loads it in
the Fabric test workflows.
