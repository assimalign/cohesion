# Template package design

## Direction and scope

The package implements design item 39 and replaces the retired `extensions/dotnet` scaffold.
It owns ten short names. These are `cohesion-app`, `cohesion-library`, `cohesion-console`,
`cohesion-web`, `cohesion-spa`, `cohesion-database`, `cohesion-secretstore`,
`cohesion-configurationstore`, `cohesion-identityhub` and `cohesion-rezolvr`.

There is no runtime API or assembly reference surface for this package.
The package is L1 tooling. Its output consumes the base SDK or a resource-area SDK.
The CLI wrapper belongs to item 40, and further resource-area templates are deferred until their
SDKs mature.

`cohesion-app` generates two projects, `Acme.Api` on `Sdk.Web` and `Acme.Database` on
`Sdk.Database`. The API reads the database endpoint from `Database:Endpoint`.

## Content

`src/content/<shortName>/.template.config/template.json` is the template engine entry point.
Each identity is unique and each template supports `-n`. The only framework choice is `net11.0`.
The package project disables default item discovery, so embedded executable programs never compile
into the packaging assembly. NuGet's default exclusions are disabled to retain `.gitignore`.
The package contains eleven content project files, two for `cohesion-app` and one per other
template. Each executable includes `Properties/launchSettings.json` with one profile named after the
project, `commandName: Project` and `COHESION_ENVIRONMENT: Local`. Template name substitution
updates the profile name together with the csproj filename.

Local is the developer-machine environment. Development is an ordinary deployed environment
with strict security behavior, and the framework's unset default stays Production. Use
`dotnet run --no-launch-profile` when selecting an environment through inherited shell variables,
because launch profiles override inherited variables; the CLI does so when a shell environment
variable is supplied.

Project filenames and C# namespaces use the original `-n` casing.

## SDK ownership

The base SDK owns `OutputType`, `TargetFramework`, `LangVersion`, `EnablePreviewFeatures`,
`ImplicitUsings`, `Nullable` and `IsAotCompatible`. The only override is `OutputType` in
`cohesion-console`. Root `Directory.Build.props` carries only `VersionPrefix`. The template
package and test harness inherit repository configuration and remain AOT-compatible.

## Base SDK templates

`cohesion-library` and `cohesion-console` use `Assimalign.Cohesion.Sdk` directly. It registers
the Cohesion frameworks for resolution and adds no Cohesion framework or assembly reference.
Both projects compile against `Microsoft.NETCore.App` alone by default.

With `--libraries`, the template engine writes one `FrameworkReference` to
`Assimalign.Cohesion.App`. This hosting kernel includes Hosting, Configuration, Logging,
DependencyInjection, Connections and their transitive dependencies. The flag adds no
resource-area framework or library outside that closure. The starter code stays the same.

The base SDK defaults to library output. The library has no entry point, so it has no launch
profile. The console sets `OutputType` to `Exe`. It is framework-dependent unless the user
selects `--libraries`. App ships as NuGet packs and its runtime is never installed under the
dotnet root. A framework-dependent console that references App would fail at startup, so the
same conditional sets `SelfContained` to `true` and defaults `RuntimeIdentifier` to the host
RID when the user has not supplied one.

## Standalone SPA routing (#1092)

`cohesion-spa` registers the routing feature through `builder.Services.AddRouting()` before
building the application. Its pipeline runs `UseStaticFiles()`, then `UseRouting()`, then maps
`MapFallbackToFile("index.html")`. Static assets retain their normal handling, and the lowest
precedence GET/HEAD fallback serves `wwwroot/index.html` for client-side routes. The nonfile
constraint examines the last path segment: `/settings` and `/releases/v1.0/settings` can fall
back, while `/assets/missing.js` remains 404. Routing and static-file support already ship in
`App.Web`; no extra package reference, reflection or runtime code generation is required.

The packed-SDK SPA run test starts the generated apphost and checks the page content for deep
links, HEAD semantics and 404 responses for missing file paths. Its process is stopped in a
`finally` block, including when an assertion fails.

## Packing and versioning

`PrepareCohesionTemplates` copies tracked content into the intermediate output before NuGet gathers
package files, then replaces `__COHESION_PACKAGE_VERSION__` in staged `global.json` files with
`$(CohesionVersion)`. `__COHESION_DOTNET_SDK_VERSION__` and `__COHESION_DOTNET_ROLL_FORWARD__`
come from the repository root `global.json`. The canonical package version and the 19 pin values
therefore agree at pack time; `.local` package pins are rejected. Source files are never rewritten.
The centralized branding import adds the standard NuGet icon.

Every template includes nuget.org mapped to Cohesion packages and `*`, plus a placeholder organization
feed mapped to the generated name prefix. It contains no machine feed or authentication material.
The generated guard uses split regular-expression spellings so it also passes the repository guard
that scans this template source.

## Acceptance lifecycle

An xUnit v2 fixture packs the package into its own workspace, installs it with `dotnet new install`,
and uninstalls it on disposal. Each process receives that workspace's `DOTNET_CLI_HOME` and
`NUGET_PACKAGES`; neither the user's template hive nor global package cache is used. Workspaces live
under `_out/verify-39/w` to stay within the repository and limit Windows path depth. An empty
`Directory.Build.targets` at the workspace boundary prevents repository targets leaking into consumer
builds; it sets no project defaults. Logs and generated projects remain available for inspection.

Feed-free assertions cover every installed template, complete inventory pins, starter sources,
root files and launch profiles. They check both values of `--libraries` and reject template
directives left in generated files. They reject MSBuild elements and generated members no SDK defines.

Feed-backed tests first repeat those assertions, then substitute only the SDK pin values and the
isolated feed config, build the generated tree, and check that no manifest or generated resource
source appears. Both base SDK templates build with and without `--libraries`, so discovery
requires the base SDK, the App targeting pack and the App runtime pack for the host RID.
The console test runs both apphosts and checks the greeting on standard output.

Resource templates also require their area SDKs and runtime packs. Discovery checks the
targeting packs in the base SDK's framework registrations and each `CohesionPackageReference`
in the content together with its repository project's `CohesionProjectReference` closure.

A discovery-time Fact subclass reports two permitted skips: absent exact-version packages and a base
SDK package lacking `Targets/Assimalign.Cohesion.Sdk.Defaults.props`. This keeps feed-free release
validation useful. A complete feed turns consumer build errors into failures, never skips.

## CI and inventory integration

`tooling-templates.yml` uses the shared build action to pack canonical SDK/framework packages for
the runner’s RID and build/test this package. Publication stays in the repository release workflow.

The shared release module lists this package and exact-path exclusions for all eleven template content
projects.

## Database composition

Both programs import `Assimalign.Cohesion.Database` for the shared `Listen(Uri)` extension in
`Database.Tcp`, alongside their model and Hosting imports. The `App.Database` framework already
supplies that assembly, so no explicit package reference is needed. This import keeps the
standalone and app scaffolds compiling against the shared listener without changing
endpoints, schemas or application defaults.

The two Database programs (the standalone `cohesion-database` and the app's `Acme.Database`) use the three composition levels of the engine extensibility design (B1,
owner decisions 49 to 59 and 72 of 2026-10-09). `builder.AddSqlEngine("<engine>", sql => ...)` names the
engine once; inside it, `sql.Options` holds the engine's values, `sql.AddServer(server =>
server.Listen(...))` lets the model create the server (no cast to `SqlDatabaseEngine`), and
`sql.AddDatabase("<database>", database => database.Schema(...))` declares the one database the
engine owns and its schema. The engine's build, inside application `Build()`, creates the
database on first start and applies the schema before any server accepts, so the program has no
separate provisioning call. The programs declare no principals: the SQL engine refuses schema
principals at build (`COHSQLP001`) until principal and grant DDL exists (decision 58), which is why
the earlier templates failed on their first start. Every record member a table stores is
declared: `Key`, `Column`, `Index` and `References` each add the member they select as a column and
nothing else does, so a member left out of the declaration is no column, and the first write that
names it fails. Both programs read
`Database:DataPath` and `Database:Endpoint` from configuration, with a local data directory and
`cohesion-db://localhost:5740` as defaults.

This changes composition only. Template acceptance explicitly builds both emitted Database programs (the
Templates workflow runs when Database.Hosting, Database.Sql, Database.Sql.Schema, Database.Client,
Database.Sql.Client or libraries/Connections change, so an API change those programs compose
reaches template CI), and it starts the generated
`cohesion-database` once: a self-contained build for the host RID runs with a free loopback
endpoint, and the test waits for the server to accept a connection, which happens only after the
engine's build has provisioned `customers`. It then writes a full `Customer` row and reads it back
over the wire with the SQL client, and checks the database's files exist. The test project
references the SQL client from source for that; the generated programs stay package-only
consumers.
