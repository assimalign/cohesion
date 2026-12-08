# Fabric (`fabric/**`)

`fabric/` is the application model: the resource model an application is declared in, the
application and resource manager contracts that read that model, and one folder per resource area
with the area's resource types. It holds no platform implementation: platforms live in
`cohesion-platforms`. Read `fabric/README.md` and the project's `docs/DESIGN.md`, when it has one,
before changing a fabric project.

## Layout

```
fabric/
├── Directory.Build.props / .targets   same defaults as libraries/ (AOT, the libraries TFM)
├── Assimalign.Cohesion.Fabric.slnx
├── Core/
│   ├── Assimalign.Cohesion.Fabric/                          shared resource model
│   ├── Assimalign.Cohesion.Fabric.Application/              application contracts
│   ├── Assimalign.Cohesion.Fabric.Application.Hosting/      application on the shared host
│   ├── Assimalign.Cohesion.Fabric.Platforms/                platform resource contracts
│   ├── Assimalign.Cohesion.Fabric.ResourceManager/          resource manager contracts
│   └── Assimalign.Cohesion.Fabric.ResourceManager.Hosting/  resource manager on the shared host
├── Identity/     Fabric.Identity, Fabric.Identity.ResourceManager
├── Networking/   Fabric.Networking, Fabric.Networking.ResourceManager (parked)
├── Programs/     Fabric.Programs
├── Storage/      Fabric.Storage, Fabric.Storage.Application, Fabric.Storage.ResourceManager
├── Web/          Fabric.Web, Fabric.Web.Application, Fabric.Web.ResourceManager
└── Workloads/    Fabric.Workloads, Fabric.Workloads.ResourceManager
```

Each project follows the library layout `{src,tests,docs}`. Not every project has `tests` and
`docs` yet. Each resolves by name through `CohesionProjectReference`. Project names in this file
drop the `Assimalign.Cohesion.` prefix.

## Naming

An area folder holds up to three kinds of project:

| Project | Holds |
| --- | --- |
| `Fabric.<Area>` | The area's model: its resource types, properties and model builder extensions |
| `Fabric.<Area>.Application` | The area's application side, where the area has one. Today Storage and Web |
| `Fabric.<Area>.ResourceManager` | The area's resource manager providers |

`Core/` follows the same split for the whole model: `Fabric` is the shared model, `.Application`
and `.Application.Hosting` the application side, `.ResourceManager` and
`.ResourceManager.Hosting` the resource manager side.

## Tier order

Decided 2026-12-07: `libraries/`, then `resources/`, then `fabric/`. Only the resource manager side
of fabric may reference `resources/`, and nothing under `resources/` references `fabric/`.

The build does not say this yet:

- COHLIB001 refuses a `resources/` reference from every fabric project, the resource manager side
  included. No fabric project references `resources/` today, so nothing trips it.
- COHRES005 and COHRES006 still describe projects under `resources/` that resolve fabric. No such
  project exists, and no project under `resources/` references `fabric/` today.

Bringing the rules to the decided order is a rule change. It needs explicit confirmation, and the
rule, this file and `fabric/README.md` change in one commit.

## Rules

All of these are in `build/Targets/Build.Rules.targets`. Each checks two layers: the
project-reference graph by the referenced project's path, then the resolved assembly closure by
name, which catches a transitive, package or `HintPath` copy. Harness folders (`tests`, `examples`,
`samples`, `fixtures`) are exempt. None has an opt-out property.

| Rule | Says | Enforced by |
| --- | --- | --- |
| **COHLIB001** | A project under `libraries/`, `fabric/` or `sdks/` never references or resolves a `resources/` project | Build error |
| **COHFAB002** | Layering inside `fabric/`. `Core/Assimalign.Cohesion.Fabric` references no other fabric project. An area model (`fabric/<Area>/Assimalign.Cohesion.Fabric.<Area>`) may reference only the shared model and other area models. Any other project under `fabric/Core/` references fabric projects under `fabric/Core/` only | Build error |
| **COHFAB003** | Within `fabric/`, only Fabric.Application.Hosting and Fabric.ResourceManager.Hosting may reference `Assimalign.Cohesion.Hosting`, `Hosting.*` or `Assimalign.Cohesion.DependencyInjection`. No shipped fabric project references Fabric.Application.Hosting | Build error |
| **COHRES005** | Inside `resources/`, only `Assimalign.Cohesion.ResourceManager.Hosting`, an area's `<Area>.ResourceProvider` and the ResourceManager area's framework producers may resolve a fabric assembly | Build error |
| **COHRES006** | A `resources/` `<Area>.ResourceProvider` never resolves its own area root | Build error |
| **COHNS001** | Every project pins `<RootNamespace>` in its own project file | Build error |

COHFAB002 puts no limit on the `.Application` and `.ResourceManager` projects of an area: they
may reference any fabric project that COHFAB003 allows.

Comments in `Build.Rules.targets` still cite older labels: F1 is COHLIB001 as it applies to
`fabric/`, F3 is COHRES005 and F6 is COHFAB002.

**The one standing exemption.** Fabric.ResourceManager.Hosting may reference the shared host and
dependency injection, as Fabric.Application.Hosting does. It is the resource manager's composition
root and runs on the shared host (decided 2026-12-07). It is the second path in COHFAB003, and it
still may not reference Fabric.Application.Hosting.

## Code rules specific to fabric

- **A resource is a typed class.** A resource derives from `Resource` and is registered through a
  `ResourceDefinition`. Its identity is a `ResourceId` (category and name) inside its application,
  and a `ResourceAddress` (application and resource ID) across applications.
- **Every resource type has one shape** (decided 2026-12-08). A constructor that takes only the
  name, a properties class that holds all of its state (`Resource<TProperties>`), `WriteProperties`
  and `IResourceReadable<TSelf>.Read` so the type can travel in a document, and its own
  `ResourceDefinition<TResource>`, returned from `CreateDefinition`, where the type has a rule or a
  property that may change through the API. A rule is a diagnostic from `ValidateAsync` with a
  code and a property path, never an exception from a constructor or a model section. A model
  section keeps only the checks that need the whole model. `WebResource` in Fabric.Web is the
  reference, and `fabric/README.md` describes the shape.
- **A cross-resource value is structural.** A value that may come from another resource is a
  `ResourceValue<T>`, `ResourceReference<TResource>` or `ResourceOutputReference`, never a string that a later
  stage interpolates.
- **Reading is strict.** `ResourceModelReader` records which properties were read, and the model
  serializer refuses a document with a property nobody read. A value of the wrong kind throws
  `InvalidDataException`. Each resource type is added to a `ResourceModelSerializerContext` once
  per category.
- **JSON is the default format and it is hidden** (decided 2026-12-07). A resource type writes
  itself through `ResourceModelWriter` and reads itself through `ResourceModelReader`, and
  `ResourceModelSerializer.Default` reads and writes the document. Apart from the item below,
  no public signature names a `System.Text.Json` type. One thing predates the decision and is not
  precedent: the generated value types still carry a public converter. Add no new public JSON type.
- **Build what the current step asks for.** A piece a later step brings stays absent rather than
  guessed, and the project's `docs/DESIGN.md` says that it is absent and what brings it.
- **Retired files are not live code.** Several projects keep files of the removed AppHost surface
  under `<Compile Remove>` as reference. They still declare the retired
  `Assimalign.Cohesion.Fabric.Providers` namespace. Do not build on them, and do not count them
  when checking what a project contains. Fabric.Storage.Application is the one project that still
  compiles code in that namespace.
- Fabric test projects load `Assimalign.Cohesion.SourceGeneration.Fabric` as an analyzer
  (`fabric/Directory.Build.targets`).

## Parked projects

| Project | State | Why |
| --- | --- | --- |
| Fabric.Networking.ResourceManager (src and tests) | Solution items only, not built, not packable, not in a workflow | Written against the removed AppHost surface |
| Fabric.Programs tests (`Assimalign.Cohesion.Fabric.ResourceModel.Programs.Tests`) | Solution item only, not built, not run by CI | Written against the removed AppHost surface |

Both solution files carry the parked projects as `File` entries under a `Parked` comment. The
Programs test project keeps its old file name so `.github/actions/build`, which builds
`<name>/tests/<name>.Tests.csproj` when it exists, does not pick it up. A parked project comes back
by rewriting it against the current model and then following the checklist below.

**Removed, to be written again.** The in-process platform project, `Fabric.InProcess`, was removed
on 2026-12-07 because it was written against the removed model and did not build. A local platform
is to be written again on this model at a later date (decided 2026-12-07). The COHFAB002 area model
pattern in `Build.Rules.targets` still excludes an `InProcess` folder, and no such folder exists now.

## Wiring a new fabric project

1. Create `fabric/<Area>/Assimalign.Cohesion.Fabric.<Name>/{src,tests,docs}` with
   `<RootNamespace>` in the project file.
2. Add the project, and its test project, to `Assimalign.Cohesion.slnx` and
   `fabric/Assimalign.Cohesion.Fabric.slnx`.
3. Add it to the `projects` list of `.github/workflows/fabric-<area>.yml`. A new area gets a new
   workflow with `area: 'fabric'` and `category: '<Area>'`, and its paths.
4. Add `fabric/<Area>/Assimalign.Cohesion.Fabric.<Name>` to the fabric block of
   `scripts/modules/CohesionPackaging.psm1`. The release inventory guard fails when a packable
   project has no matrix entry or is missing from the inventory.
5. Regenerate `docs/DEPENDENCIES.md` with
   `pwsh -NoProfile -File scripts/Update-CohesionDependencyGraph.ps1`, then check it with `-Check`.
6. Add the project to the project map in `fabric/README.md`.
