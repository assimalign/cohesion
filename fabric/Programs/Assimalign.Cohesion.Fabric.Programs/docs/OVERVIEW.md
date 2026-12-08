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

A project is named by a type, so that a section accepts only a project that backs its resource:

```csharp
public static class Projects
{
    public sealed class Storefront : IProgramProject<WebResource>
    {
        public static string Path => "../Storefront/Storefront.csproj";

        public static string? AssemblyName => "Storefront";
    }
}
```

An area's section then declares a resource from it. The project's path and assembly name are on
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
