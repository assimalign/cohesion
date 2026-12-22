# Assimalign.Cohesion.Templates

The package supplies ten Cohesion .NET CLI templates with eleven project files. Each executable
has an authored `Program.cs`. Every template pins the complete 19-SDK inventory plus the
repository's .NET SDK version.

```bash
dotnet new install Assimalign.Cohesion.Templates
dotnet new cohesion-app -n Acme
```

The standalone resource names are `cohesion-web`, `cohesion-spa`, `cohesion-database`,
`cohesion-secretstore`, `cohesion-configurationstore`, `cohesion-identityhub` and `cohesion-rezolvr`.
Use `-n` to name a project.

`cohesion-app` generates two executable projects, `Acme.Api` and `Acme.Database`. The API reads
its database endpoint from `Database:Endpoint`. See the [design](DESIGN.md) for the template layout.

`cohesion-spa` serves `wwwroot` and falls back to `index.html` for GET/HEAD client-side routes
such as `/settings`. Missing assets whose last path segment names a file remain 404 responses.

## Base SDK templates

```bash
dotnet new cohesion-library -n Acme.Contracts
dotnet new cohesion-console -n Acme.Tools --libraries
```

`cohesion-library` and `cohesion-console` use `Assimalign.Cohesion.Sdk`. The base SDK adds no
Cohesion framework or assembly reference. Both projects compile against `Microsoft.NETCore.App`
alone by default. Pass `--libraries` to reference `Assimalign.Cohesion.App`, the hosting kernel
for Hosting, Configuration, Logging, DependencyInjection, Connections and their dependencies.
The flag leaves the starter code unchanged and adds no resource framework or unrelated libraries.

The library has no launch profile because it has no entry point. The console sets `OutputType`
to `Exe` because the base SDK defaults to library output. The console is framework-dependent
by default. With `--libraries` it builds self-contained for the host RID because App ships in
NuGet runtime packs and is absent from the .NET installation.

## Generated files

Generated root files include `Directory.Build.props`, `global.json`, `nuget.config`, `.gitignore`
and a credential guard workflow. Replace the organization feed placeholder before using your own
packages. Authentication belongs outside tracked files. Each executable also includes
`Properties/launchSettings.json` with a project-named profile that sets
`COHESION_ENVIRONMENT=Local`. For an explicit shell environment, use `dotnet run --no-launch-profile`
so launch settings do not override it. Development is a strict deployed environment; the
framework's unset default remains Production.

The template package contains content only, with no runtime dependency or public assembly API.
Generated projects consume Cohesion SDK packages and the framework packs they reference.

## Verification

Build and verify from the repository root:

```powershell
dotnet build build/Tasks
dotnet build tooling/templates/Assimalign.Cohesion.Templates/src/Assimalign.Cohesion.Templates.csproj
dotnet test tooling/templates/Assimalign.Cohesion.Templates/tests/Assimalign.Cohesion.Templates.Tests.csproj
dotnet pack tooling/templates/Assimalign.Cohesion.Templates/src/Assimalign.Cohesion.Templates.csproj -o _out/verify-39
```

Feed-free tests always install and instantiate the full roster. Set `COHESION_TEMPLATES_TEST_FEED`
and `COHESION_TEMPLATES_TEST_PACKAGE_VERSION` to exercise builds against a prepared package feed.
Defaults are `_out/packages` and the canonical version with `.local` appended. Test discovery
reports exact missing packages or an SDK pack without executable defaults as skips. With the feed
present, the tests build both base SDK templates and run the console with and without `--libraries`.
Self-contained builds restore the matching `Microsoft.NETCore.App` runtime pack from nuget.org.
The database test starts the generated `cohesion-database` and writes and reads one full
customer row over the wire.

The standalone Database template and the app's Database import `Assimalign.Cohesion.Database` for
the shared `Listen(Uri)` extension. `App.Database` already carries `Database.Tcp`; generated
projects need no extra package reference.
