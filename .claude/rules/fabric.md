# Fabric (`fabric/**`)

`fabric/` is the application model: the resource model an application is declared in, the
application and resource manager contracts that read that model, and one folder per resource area
with the area's resource types. It also holds the in-process platform. Container platforms live in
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
│   ├── Assimalign.Cohesion.Fabric.ResourceManager.Client/   HTTP client and application runner
│   └── Assimalign.Cohesion.Fabric.ResourceManager.Hosting/  resource manager on the shared host
├── Identity/     Fabric.Identity, Fabric.ResourceManager.Identity
├── InProcess/    Fabric.ResourceManager.InProcess, Fabric.ResourceManager.Hosting.InProcess
├── Networking/   Fabric.Networking, Fabric.ResourceManager.Networking (parked)
├── Programs/     Fabric.Programs
├── Storage/      Fabric.Storage, Fabric.ResourceManager.Storage
├── Web/          Fabric.Web, Fabric.ResourceManager.Web
└── Workloads/    Fabric.Workloads, Fabric.ResourceManager.Workloads
```

Each project follows the library layout `{src,tests,docs}`. Every shipped project has `docs`. Two
have no test project that runs: Fabric.Application, which holds interfaces only and is tested
through Fabric.Application.Hosting, and Fabric.Programs, whose tests are parked. Each resolves by
name through `CohesionProjectReference`. Project names in this file drop the `Assimalign.Cohesion.`
prefix.

## Naming

An area folder holds up to two projects:

| Project | Holds |
| --- | --- |
| `Fabric.<Area>` | The area's model: its resource types, properties, categories, resource ID helpers and model builder section |
| `Fabric.ResourceManager.<Area>` | The area's resource manager providers |

The resource manager side is named `Fabric.ResourceManager.<Area>`, never `Fabric.<Area>.ResourceManager`
(decided 2026-12-08). The folder, the project file, the assembly, the root namespace and the package all
carry that name, because the release inventory and the boundary rules read a project's file name as its
assembly name. The namespace nests under `Assimalign.Cohesion.Fabric.ResourceManager`, so a file in it
imports neither that namespace nor `Assimalign.Cohesion.Fabric`.

No area has a `Fabric.<Area>.Application` project. What an AppHost writes for an area is the area's model
builder section, and it lives in the area model.

`Core/` splits the whole model the same way: `Fabric` is the shared model, `.Application` and
`.Application.Hosting` the application side, and `.ResourceManager`, `.ResourceManager.Client` and
`.ResourceManager.Hosting` the resource manager side.

## Tier order

The tier order is `libraries/`, then `resources/`, then `fabric/` (decided 2026-12-07).
Only the resource manager side of fabric may reference `resources/`, and nothing under `resources/`
references `fabric/`.

COHLIB001 allows exactly one Fabric project, by path (decided 2026-12-09):
`fabric/Core/Assimalign.Cohesion.Fabric.ResourceManager.Hosting/src/Assimalign.Cohesion.Fabric.ResourceManager.Hosting.csproj`.
Its Web references are private. A project that references Fabric.ResourceManager.Hosting still resolves
no resources assembly for compilation, and COHLIB001 still guards it.

Allowing another project is a rule change that needs explicit confirmation. Change the rule, this file
and `fabric/README.md` in one commit. COHRES005 and COHRES006 cover earlier resource projects that
would resolve fabric. No project uses them.

## Rules

All of these are in `build/Targets/Build.Rules.targets`. Each checks two layers: the
project-reference graph by the referenced project's path, then the resolved assembly closure by
name, which catches a transitive, package or `HintPath` copy. Harness folders (`tests`, `examples`,
`samples`, `fixtures`) are exempt. None has an opt-out property.

| Rule | Says | Enforced by |
| --- | --- | --- |
| **COHLIB001** | A project under `libraries/`, `fabric/` or `sdks/` cannot reference or resolve `resources/` projects. The exact Fabric.ResourceManager.Hosting project and same-area SDKs are the exceptions | Build error |
| **COHFAB002** | Layering inside `fabric/`. `Core/Assimalign.Cohesion.Fabric` references no other fabric project. An area model (`fabric/<Area>/Assimalign.Cohesion.Fabric.<Area>`) may reference only the shared model and other area models. Any other project under `fabric/Core/` references fabric projects under `fabric/Core/` only | Build error |
| **COHFAB003** | Within `fabric/`, only Fabric.Application.Hosting, Fabric.ResourceManager.Hosting and Fabric.ResourceManager.Hosting.InProcess may reference `Assimalign.Cohesion.Hosting`, `Hosting.*` or `Assimalign.Cohesion.DependencyInjection`. No shipped fabric project references Fabric.Application.Hosting | Build error |
| **COHRES005** | Inside `resources/`, only `Assimalign.Cohesion.ResourceManager.Hosting`, an area's `<Area>.ResourceProvider` and the ResourceManager area's framework producers may resolve a fabric assembly | Build error |
| **COHRES006** | A `resources/` `<Area>.ResourceProvider` never resolves its own area root | Build error |
| **COHNS001** | Every project pins `<RootNamespace>` in its own project file | Build error |

COHFAB002 puts no limit on an area's `Fabric.ResourceManager.<Area>` project: it may reference any
fabric project that COHFAB003 allows.

Comments in `Build.Rules.targets` still cite older labels: F1 is COHLIB001 as it applies to
`fabric/`, F3 is COHRES005 and F6 is COHFAB002.

**The two standing exemptions.** Fabric.ResourceManager.Hosting may reference the shared host and
dependency injection, as Fabric.Application.Hosting does. It is the resource manager's composition
root and runs on the shared host (decided 2026-12-07). Fabric.ResourceManager.Hosting.InProcess
also may reference them. It is the composition root that runs one resource manager and its
programs in one process (decided 2026-12-08). COHFAB003 names each exact project path. Neither
resource manager hosting project may reference Fabric.Application.Hosting.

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
  when checking what a project contains. No project compiles code in that namespace.
- **A project type is generated, never written by hand in an application host** (decided 2026-12-08).
  A project's SDK says which resource it backs (`CohesionProgramResourceType`, set by `Sdk.Web`), and
  `Assimalign.Cohesion.SourceGeneration.Fabric` writes `Projects.<Name>` for each project the host
  references. `Assimalign.Cohesion.Fabric.Programs` carries the generator and its build step. A project
  here that needs a generated type opts in as `Assimalign.Cohesion.Fabric.Web.Tests` does. Fabric test
  projects do not load the generator by default.

## Design rules for an area (decided 2026-12-08)

An area model keeps its categories, its resource ID helpers and its model builder section in one public
static partial class, `src/Extensions/<Area>ResourceExtensions.cs`. `WebResourceExtensions` in Fabric.Web is
the reference.

1. **A resource ID helper is a static extension method on `ResourceId`.** One per resource type, named
   `Get<Category>Id`, taking the `ResourceName`:

   ```csharp
   extension(ResourceId)
   {
       /// <summary>
       /// Gets the resource ID of the Web application with the supplied name.
       /// </summary>
       public static ResourceId GetWebAppId(ResourceName name)
       {
           return new ResourceId(name, ResourceCategory.WebApp);
       }
   }
   ```

   A resource type has no static `GetId`, and shipped code outside the helper does not build an ID from a
   category by hand.

2. **A category is a static extension property on `ResourceCategory`.**

   ```csharp
   extension(ResourceCategory)
   {
       /// <summary>
       /// Gets the category of Web applications.
       /// </summary>
       public static ResourceCategory WebApp => new("cohesion.web", "app");
   }
   ```

   The resource type, its provider and its tests read the member. No area has a `<Area>ResourceTypes`
   class, and no shipped code repeats the category's two strings. A member is named for the area and
   then the type (`WebApp`, `StorageVolume`, `NetworkingGateway`, `IdentityRoleDefinition`; decided
   2026-12-08), and says it once where the two repeat (`Identity`, `Workload`). The ID helper is
   `Get<Member>Id`. The area in front keeps two areas from claiming one member name: `ResourceCategory`
   is one type, so a clash would be a compile error in any project that imports both.

3. **A program resource is declared through `ProgramResourceBuilder`.** The area's section is an
   extension property on `IResourceModelBuilder` that returns the builder:

   ```csharp
   extension(IResourceModelBuilder builder)
   {
       /// <summary>
       /// Gets the Web section for the application.
       /// </summary>
       public ProgramResourceBuilder<WebResource, WebResourceProperties> Web
       {
           get
           {
               return new(builder, (name, _) => new WebResource(name));
           }
       }
   }
   ```

   The rule covers a resource that derives from `ProgramResource<TProperties>`. An area whose resources
   are not programs returns its own section type from the same kind of property (`builder.Storage`,
   `builder.Networking`, `builder.Workloads`). Workloads keeps its own section although a workload can
   run a project (decided 2026-12-08): a workload declared from an image has no program, so the resource
   is not a `ProgramResource`. Its project method carries the builder's name,
   `AddProject<TProject>(name, configure)`, so a project is declared the same way in every area. A
   section sets what the caller supplies and nothing else: the rules on a resource's properties run when
   its definition is validated.

4. **The resource manager side of an area is `Fabric.ResourceManager.<Area>`.** See "Naming".

**Namespace.** The extension class declares `Assimalign.Cohesion.Fabric`, whatever its project pins, so the
members appear wherever the model is imported. It is the one file under `Extensions/` in a fabric project
that does not declare its project's root namespace (`general-rules.md`), and it says so in a comment above
its namespace line where the two differ.

## Standing conventions (recorded 2026-12-08)

The inventory of 2026-12-08 found these and left them as they are. Each is the convention for `fabric/`,
so an audit does not raise it and a change does not "fix" it in passing. Changing one is a decision of
its own.

- **File names.** A family of nested or variant types keeps grouped names (`IdentityResource.<Variant>.cs`),
  and two types of one name are told apart by an arity suffix (`Resource.TProperties.cs`,
  `ResourceBinding.TReference.cs`).
- **Feature namespaces in the root project.** `Assimalign.Cohesion.Fabric.Diagnostics` and
  `Assimalign.Cohesion.Fabric.Serialization` stay. `IResourceReadable<TSelf>` lives in `Serialization/`
  with that namespace, not under `Abstractions/`. Folding them into the root namespace is a breaking
  rename for every platform package.
- **Types that declare the root namespace from another project.** Fabric.Identity and Fabric.Programs pin
  `RootNamespace` to `Assimalign.Cohesion.Fabric`, and Networking's two public interfaces,
  `INetworkingResource` and `INetworkingResourceExtension`, declare it as well. Internal types follow
  their folder: a type under `Internal/` declares `<RootNamespace>.Internal`.
- **Test fixtures** live in a `TestObjects` folder and namespace of their test project.
- **Display names.** Every test has one, `Cohesion Test [<Tag>] - <Subject>: Should ...`, and one test
  project uses one tag.
- **Cancellation in tests.** A test passes a cancellation token only where cancellation is the scenario.
- **Project files.** `Nullable` is set in each project file, and each test project lists its own
  package group. Neither is centralized.

## Parked projects

| Project | State | Why |
| --- | --- | --- |
| Fabric.ResourceManager.Networking (src and tests) | Solution items only, not built, not packable, not in a workflow | Written against the removed AppHost surface |
| Fabric.Programs tests (`Assimalign.Cohesion.Fabric.ResourceModel.Programs.Tests`) | Solution item only, not built, not run by CI | Written against the removed AppHost surface |

Both solution files carry the parked projects as `File` entries under a `Parked` comment. The
Programs test project keeps its old file name so `.github/actions/build`, which builds
`<name>/tests/<name>.Tests.csproj` when it exists, does not pick it up. A parked project comes back
by rewriting it against the current model and then following the checklist below.

`Fabric.ResourceManager.InProcess` runs workload and volume providers against the current model.
It owns entry-point tasks. `Fabric.ResourceManager.Hosting.InProcess` composes the platform with
one resource manager and owns their lifetime.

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
