# Assimalign.Cohesion.Fabric.Programs

The shared contracts of program resources: resources whose desired state names a project to run. Web is the first
one. The project references `Assimalign.Cohesion.Fabric` only; `Fabric.Web`, `Fabric.Workloads` and
`Fabric.ResourceManager.Web` reference it. See the [fabric project map](../../../README.md).

| Type | Role |
| --- | --- |
| `IProgramProject<TResource>` | A project, as a type: its `Path`, its optional `AssemblyName`, and the resource type it backs |
| `ProgramInfo` | The program a resource runs: `ProjectPath` and `AssemblyName` |
| `ProgramResourceProperties` | The base properties of a program resource. It holds `Program` |
| `ProgramResource<TProperties>` | The base class of a program resource |
| `ProgramResourceDefinition<TResource, TProperties>` | The base definition of a program resource |
| `ProgramResourceBuilder<TResource, TProperties>` | The section an area exposes on a model builder, with `AddProject<TProject>(name, configure)` |

The types are in the `Assimalign.Cohesion.Fabric` namespace, the same as the model they extend.

## Usage

An AppHost can wrap its runner to resolve program images first.

```csharp
var builder = ApplicationBuilder.Create(tenant, "storefront",
    Projects.WithImages(runner, new ProgramImages { Registry = "registry.example/team" }));
```

`Projects.WithImages(runner)` publishes the AppHost's referenced program projects to the local engine in
Release. Use `Projects.WithImages(runner, new ProgramImages { ImagesFile = path })` to read a pipeline's
JSON object keyed by `Projects.<Name>.Path`. A pipeline using the Cohesion SDK can produce that file with
this command.

```shell
dotnet build <AppHost project> -t:CohesionPublishProgramImages -p:CohesionProgramImageRegistry=registry.example/team -p:CohesionProgramImagesFile=images.json
```

`ProgramImages` exposes the same model transformation independently of the AppHost runner.

A project is named by a type, so that a section accepts only a project that backs its resource. The build
writes that type. For a referenced project `Storefront` built with `Assimalign.Cohesion.Sdk.Web` it generates:

```csharp
internal static partial class Projects
{
    internal sealed class Storefront : IProgramProject<WebResource>
    {
        public static string Path => "../Storefront/Storefront.csproj";

        public static string? AssemblyName => "Storefront";
    }
}
```

The path is relative to the referencing project. A dot in the project's name becomes an underscore:
`Identity.Database` is `Projects.Identity_Database`. `Projects` is partial, so a type for a project that is not
referenced can be written beside the generated ones.

This package carries what that takes: the generator `Assimalign.Cohesion.SourceGeneration.Fabric` and a build
step that asks every project reference what it backs. A project that references Fabric.Programs in this
repository, instead of its package, opts in by hand, as `Assimalign.Cohesion.Fabric.Web.Tests` does.

An area's section then declares a resource from the type. The project's path and assembly name are on
`web.Properties.Program` before the callback runs:

```csharp
builder.Web.AddProject<Projects.Storefront>("storefront", (context, web) =>
{
    web.Properties.Cors.AllowedOrigins.Add("https://www.contoso.com");
});
```

`builder.Web` comes from `Assimalign.Cohesion.Fabric.Web`. Passing a project that backs another resource type does
not compile.

The design is in [DESIGN.md](DESIGN.md).
