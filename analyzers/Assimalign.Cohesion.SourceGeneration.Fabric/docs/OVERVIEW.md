# Assimalign.Cohesion.SourceGeneration.Fabric Overview

The fabric generator writes a project type for each program project an application host references, so
the host names a project as a type argument: `builder.Web.AddProject<Projects.Storefront>("storefront", ...)`.

When an AppHost can see `IApplicationRunner` and `ProgramImages`, the generator also emits
`Projects.WithImages` to resolve program images before the runner receives the model. The method accepts
optional `ProgramImages` options for the child build or a pipeline image map.

For a referenced project `Storefront` built with `Assimalign.Cohesion.Sdk.Web` it generates:

```csharp
internal static partial class Projects
{
    internal sealed class Storefront : global::Assimalign.Cohesion.Fabric.IProgramProject<global::Assimalign.Cohesion.Fabric.Web.WebResource>
    {
        private Storefront()
        {
        }

        public static string Path => "../Storefront/Storefront.csproj";

        public static string? AssemblyName => "Storefront";
    }
}
```

`Projects` is in the global namespace and is partial, so a host can add its own project types beside the
generated ones. The type's name is the project's name with every character an identifier cannot hold
replaced by an underscore: `Identity.Database` becomes `Projects.Identity_Database`.

| Diagnostic | Severity | Reports |
| --- | --- | --- |
| `COHFAB105` | Warning | A referenced project names a resource type this project cannot use. No project type is generated for it |
| `COHFAB106` | Error | Two referenced projects give the same project type name. The second gets no project type |

`Assimalign.Cohesion.Fabric.Programs` carries the generator and the build step that feeds it. A project
that references Fabric.Programs in this repository, instead of its package, opts in by hand:

```xml
<ItemGroup>
	<CohesionAnalyzerReference Include="Assimalign.Cohesion.SourceGeneration.Fabric" />
</ItemGroup>
<Import Project="..\..\..\Programs\Assimalign.Cohesion.Fabric.Programs\buildTransitive\Assimalign.Cohesion.Fabric.Programs.targets" />
```

See [DESIGN.md](DESIGN.md) for how a project says what it backs and what the generator refuses.
