# SDK consumer smoke

These package-only consumers exercise the base, Web, and Database SDKs. The App and Analyzer
executables opt into the App hosting kernel explicitly; the analyzer consumer also references the
ordinary ObjectMapping package, which delivers its own generator. The Orm consumer references the
ORM package of one database only, and gets the generator from the package of the ORM base. Each
project is non-packable and leaves `TargetFramework` to its SDK. The Analyzer project emits
compiler-generated files in Release and suppresses `CA2252` for its preview API usage.

From the repository root, prepare the host-RID feed and run the smoke:

```powershell
$version = (& ./scripts/Get-CohesionVersion.ps1).Trim()
$commit = (git rev-parse HEAD).Trim()
$rid = (dotnet --info | Select-String '^\s*RID:\s*(\S+)').Matches[0].Groups[1].Value
$packages = Join-Path (Get-Location).Path '_out/release/packages'
./scripts/Pack-Release.ps1 -Version $version -RepositoryCommit $commit -RuntimeIdentifier $rid -SkipLibraries
foreach ($project in @(
    'libraries/Connections/Assimalign.Cohesion.Connections'
    'libraries/Core/Assimalign.Cohesion.Core'
    'libraries/ObjectMapping/Assimalign.Cohesion.ObjectMapping'
    'libraries/Orm/Assimalign.Cohesion.Orm'
    'resources/Database/Assimalign.Cohesion.Database.Client'
    'resources/Database/Assimalign.Cohesion.Database.Protocol'
    'resources/Database/Assimalign.Cohesion.Database.Sql.Client'
    'resources/Database/Assimalign.Cohesion.Database.Sql.Orm'
    'resources/Database/Assimalign.Cohesion.Database.Sql.Protocol'
    'resources/Database/Assimalign.Cohesion.Database.Types')) {
    dotnet pack "./$project/src/$(Split-Path -Leaf $project).csproj" -c Release "-p:PackageOutputPath=$packages"
}
./scripts/sdks/Invoke-SdkConsumerSmoke.ps1 -PackageDirectory ./_out/release/packages -Version $version -RuntimeIdentifier $rid
```

The harness copies this sample into an isolated workspace, excluding `bin` and `obj`, rewrites
the `cohesion-smoke` NuGet source to the supplied feed, and generates `global.json` with the
repository's .NET SDK settings and the three Cohesion SDKs pinned to the supplied version.
`-SampleDirectory` accepts an alternative source directory; `-WorkingDirectory` selects the
workspace parent. The checked-in NuGet source resolves to `_out/release/packages` in this repo.

All five consumers build in Release, publish self-contained for the host RID, and run with exact
stdout assertions. The Database consumer builds `Queries/FindUser.csql`, `.coql` and `.cgql`
with the SDK's three parsers. It prints the constants `SqlFiles.Queries.FindUser`,
`OqlFiles.Queries.FindUser` and `GqlFiles.Queries.FindUser` on one line. The Database
reference pack supplies the generator. No database engine starts.
The Analyzer consumer must produce exactly one `*.MapperProfile.g.cs`
containing `TryConfigureGenerated`. `sdk-smoke.yml` runs this harness on Windows, Linux, and macOS;
`release.yml` validates consumers against the release artifact using the same harness.

These projects stay outside repository solutions because their SDKs resolve from the packed feed.
They do not depend on `dotnet new` templates.
