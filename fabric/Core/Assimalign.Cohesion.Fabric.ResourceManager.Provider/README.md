# Domain resource providers

A domain owns a class library that builds one scoped `ResourceModel`. Its Resource Manager owns
the executable. Pin `Assimalign.Cohesion.Sdk`, `Assimalign.Cohesion.Sdk.Fabric.Resources` and
`Assimalign.Cohesion.Sdk.Fabric.ResourceManager` in the consuming solution's `global.json`
under `msbuild-sdks`, using the versions installed in your feed.

## Declare and build a domain

```xml
<Project Sdk="Assimalign.Cohesion.Sdk.Fabric.Resources">
  <PropertyGroup>
    <RootNamespace>BookStore.Users</RootNamespace>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Assimalign.Cohesion.Fabric.Web" Version="$(CohesionVersion)" />
    <ProjectReference Include="../BookStore.Users.Service/BookStore.Users.Service.csproj" />
  </ItemGroup>
</Project>
```

The SDK calls the static `Resources.Build()` method in the project's root namespace. It may be
internal. Set `CohesionResourceModelFactory` to a fully qualified method name to use another
entry point. Build a fresh model on every call. [BookStore declaration](../../../fixtures/SdkSmoke/Fabric/BookStore.Users.Resources/Resources.cs)

`dotnet build` validates the resources and writes `<AssemblyName>.fabric.json` beside the library.
`dotnet pack` includes the library and a copy of that manifest under `fabric/` in the NuGet package.
When distributing the library for in-process use, publish its referenced program packages to the
same feed. A package consumer can call the domain's public factory, such as
`BookStore.Users.Generated.FabricResources.Create()`.

## Run in process

Use the host SDK on the Resource Manager executable. Opt each local domain in on the project reference.

```xml
<Project Sdk="Assimalign.Cohesion.Sdk.Fabric.ResourceManager">
  <ItemGroup>
    <ProjectReference Include="../BookStore.Users.Resources/BookStore.Users.Resources.csproj"
                      CohesionInProcess="true" />
  </ItemGroup>
</Project>
```

The host's root namespace gets `InProcessResources.Providers`. Each provider exposes
`BuildModelAsync(cancellationToken)` and a `Programs` dictionary keyed by the project paths
in that model. The manager can pass the returned model to its planner and give its in-process
platform the matching program table. A single host can reference multiple domains.

## Publish

`dotnet publish` places the deployment manifest in the publish directory. Project-backed programs
use the existing image publisher. To use images built by CI, supply `CohesionProgramImagesFile`
with a JSON map from project path to image reference.

To submit the published manifest, set `CohesionResourceManagerDeploymentUri` to the manager's
full deployment endpoint in the domain's publish profile. The SDK posts the published JSON once.
An unsuccessful response fails the publish. For a manager that accepts bearer authentication,
set `COHESION_RESOURCE_MANAGER_TOKEN` in the publishing process's environment and use HTTPS.
