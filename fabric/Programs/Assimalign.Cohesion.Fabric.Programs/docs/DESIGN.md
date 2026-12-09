# Assimalign.Cohesion.Fabric.Programs design

## Design intent

A program resource is, underneath, a project the platform runs. A Web application is the first one. This project
holds what program resources share, once: how a project is named, where the program sits in
a resource's properties, and the section an application uses to declare one. An area that adds a program resource
then writes only what is its own.

## Family map

The diagram shows the references to and from this project. An arrow means "references".

```mermaid
flowchart LR
    Programs["Fabric.Programs"] --> Fabric["Fabric"]
    Web["Fabric.Web"] --> Programs
    Workloads["Fabric.Workloads"] --> Programs
    RmWeb["Fabric.ResourceManager.Web"] --> Programs
```

`Fabric.Workloads` references it for `ProgramInfo` and `IProgramProject<TResource>` only: a workload is not a
program resource, because a workload declared from an image has no program. `Fabric.ResourceManager.Web`
references it to copy a Web resource's program onto the workload it plans.

## Decisions

**A project is a type.** `IProgramProject<TResource>` has only static members: `Path`, and `AssemblyName` with a
default of `null`. `AddProject<TProject>` takes the project as a type argument constrained to
`IProgramProject<TResource>`, so a section accepts only a project that backs its own resource type, and the
compiler checks it. A project type is never instantiated.

**The build writes the project type** (decided 2026-12-08). A project's SDK says which resource the project backs:
`Assimalign.Cohesion.Sdk.Web` sets `CohesionProgramResourceType` to the Web resource, and the base SDK's
`GetCohesionProgramProject` target returns it with the project's path, name and assembly name.
`buildTransitive/Assimalign.Cohesion.Fabric.Programs.targets` asks every project reference and hands the answers to
the compiler, and the generator this package carries writes `Projects.<Name>`. The package holds both because no
AppHost SDK exists to hold them. The generator's design is in
[its own document](../../../../analyzers/Assimalign.Cohesion.SourceGeneration.Fabric/docs/DESIGN.md).

**The program is on the base properties.** `ProgramResourceProperties.Program` is a `ProgramInfo`, never `null` by
default, with settable `ProjectPath`, `AssemblyName` and `Image`. Every program resource therefore keeps its program in
the same place, where a provider can read it without knowing the resource's type.

**The section is one generic class** (decided 2026-12-08). An area exposes
`ProgramResourceBuilder<TResource, TProperties>` as an extension property of `IResourceModelBuilder` and supplies
only a factory that creates the resource from its name:

```csharp
extension(IResourceModelBuilder builder)
{
    public ProgramResourceBuilder<WebResource, WebResourceProperties> Web
    {
        get
        {
            return new(builder, (name, _) => new WebResource(name));
        }
    }
}
```

`AddProject` registers a deferred step with the model builder. On each build the step calls the factory, sets
`Properties.Program` from the project type, then runs the callback, so the callback sees the program and may
change it.

**The base definition adds no rule.** `ProgramResourceDefinition<TResource, TProperties>` only fixes the type
relationship. Web requires a program project path or image and reports `WebProjectPathMissing` when both are absent.

## Publishing program images

`CohesionPublishProgramImages` uses the same project discovery as the generator. It invokes the base SDK's
`CohesionPublishProgramImage` for each discovered project and writes a JSON object to `CohesionProgramImagesFile`.
The keys match the relative, forward-slash paths on `Projects.<Name>.Path`. This target runs on explicit invocation.
It forwards the image registry, repository, archive, runtime and configuration options, together with `LocalRegistry` when set.
An archive path names the output file for one program or a directory of project-named archives for several.

| Property | Effect |
| --- | --- |
| `CohesionProgramImageRegistry` | Registry host with an optional repository prefix. The default uses the local engine. |
| `CohesionProgramImageRepository` | Repository name. Defaults to the lower-case project name. |
| `CohesionProgramImageArchive` | Archive destination. Takes precedence over the registry or local engine. |
| `CohesionProgramImageRuntime` | Linux runtime identifier. Defaults to `linux-x64`. |
| `CohesionProgramImageConfiguration` | Configuration for the program restore and publish. Defaults to `Release`. |

The map uses `repository:<tag>` for a local load or archive and `registry/repository:<tag>` for a registry push.
The tag tracks published files. A manifest digest can change when the SDK's image bytes change even though the
program files are identical, which would trigger a workload replacement.

`ProgramImages.ApplyAsync` reads a supplied image map or starts `dotnet build` against the AppHost project to
produce one in a temporary file. Its `Registry`, `Archive`, and `Configuration` options configure that build.
It forwards the build output, reports captured output with a failing exit code, and bounds the output drain.
It copies each program resource that needs an image and preserves its prerequisites, bindings and metadata. Resources
with an image keep it. A model that needs no images is returned as given.

COHFAB002 keeps `Fabric.Programs` independent of the application contracts. The generator emits
`Projects.WithImages` in the AppHost, which can reference both packages. The generated runner applies
`ProgramImages` before invoking the inner runner. The build exposes `CohesionAppHostProjectFile` to the compiler
so the generator can place the absolute path in `Projects.Images.g.cs`. This keeps machine-specific data out of
`Projects.g.cs` and lets the runner use the path without reflection. The generated method accepts optional
`ProgramImages` options and supplies the AppHost path when both `ImagesFile` and `ProjectFile` are null.

## Error model

| Condition | Result |
| --- | --- |
| A `null` model builder or factory passed to the section's constructor | `ArgumentNullException` |
| A `null` callback passed to `AddProject` | `ArgumentNullException` |
| A project that backs another resource type | A compiler error |
| An image map has no entry for a program project | `InvalidOperationException` naming the resource and project |
| Invalid JSON or an image map with a shape other than an object of strings | `InvalidDataException` naming the file, with the `JsonException` inside |
| The image map file is missing | The file system exception, such as `FileNotFoundException` |
| A model needs images and neither `ImagesFile` nor `ProjectFile` is supplied | `InvalidOperationException` |

Nothing here checks that a project's path exists. The model names a project; it does not load it.

## AOT posture

Project members are static interface members resolved at compile time. The image map uses a source-generated
JSON context.

## Extending

A new program resource needs, in its own area model: properties that derive from `ProgramResourceProperties`, a
resource that derives from `ProgramResource<TProperties>`, a definition that derives from
`ProgramResourceDefinition<TResource, TProperties>` with the area's rules, and the section as an extension property
in the area's `src/Extensions/<Area>ResourceExtensions.cs`.

## Not here yet

- Only `Assimalign.Cohesion.Sdk.Web` marks a project. Which SDK marks a project that backs a plain workload is
  open, so no project type is generated for one. An SDK for an AppHost is not built, which is why this package
  carries the build step, and why a project inside this repository imports that file by path.
- `src/Abstractions/IProgramDeclaration.cs` and `src/ProgramResourceIdentity.cs` are excluded from the build. They
  belong to the removed AppHost surface and are kept as reference.
- The test project beside this one is parked. `Fabric.Web.Tests` covers `AddProject`, and
  `Fabric.ResourceManager.Hosting.InProcess.Tests` covers image application and the generated runner using the
  runnable InProcess AppHost and Web fixtures.

## Non-goals

- No sizing, scale, placement or port settings. Those belong to the workload a platform runs.
