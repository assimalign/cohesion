#Requires -Version 7.0
<#
.SYNOPSIS
    Validates Cohesion SDK and shared-framework packages through isolated consumers.

.DESCRIPTION
    Copies package-only consumers for the base, Web, and Database SDKs plus an analyzer-bearing
    base-SDK profile. Each consumer is built, published self-contained for the supplied runtime
    identifier, and run. The analyzer profile also proves that an ordinary ObjectMapping package
    reference delivers its generator after ObjectMapping leaves the App hosting kernel.

.PARAMETER PackageDirectory
    Directory containing the Cohesion SDK and framework .nupkg files to validate.

.PARAMETER Version
    Exact Cohesion package version the generated global.json pins.

.PARAMETER RuntimeIdentifier
    Host runtime identifier used for self-contained publication.

.PARAMETER WorkingDirectory
    Optional parent for the isolated consumer workspace. Defaults to RUNNER_TEMP in CI and
    _out/sdk-smoke locally.

.PARAMETER SampleDirectory
    Optional checked-in consumer source directory. Defaults to fixtures/SdkSmoke in the repository.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PackageDirectory,

    [Parameter(Mandatory)]
    [string] $Version,

    [Parameter(Mandatory)]
    [string] $RuntimeIdentifier,

    [string] $WorkingDirectory,

    [string] $SampleDirectory
)

$ErrorActionPreference = 'Stop'

$versionPattern = '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$'
if ($Version -notmatch $versionPattern) {
    throw "Version '$Version' must use MAJOR.MINOR.PATCH[-PRERELEASE]."
}
if ([string]::IsNullOrWhiteSpace($RuntimeIdentifier)) {
    throw 'RuntimeIdentifier cannot be empty.'
}

$packageDirectory = (Resolve-Path -LiteralPath $PackageDirectory).Path
$repositoryDirectory = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (-not $SampleDirectory) {
    $SampleDirectory = Join-Path $repositoryDirectory 'fixtures/SdkSmoke'
}
if (-not (Test-Path -LiteralPath $SampleDirectory -PathType Container)) {
    throw "SdkSmoke sample directory '$SampleDirectory' does not exist."
}
$SampleDirectory = (Resolve-Path -LiteralPath $SampleDirectory).Path
if (-not $WorkingDirectory) {
    $WorkingDirectory = if ($env:RUNNER_TEMP) {
        Join-Path $env:RUNNER_TEMP 'cohesion-sdk-smoke'
    }
    else {
        Join-Path $repositoryDirectory '_out/sdk-smoke'
    }
}

$workingDirectory = [System.IO.Path]::GetFullPath($WorkingDirectory)
$workspace = Join-Path $workingDirectory ([Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workspace -Force | Out-Null

$sdkPackageId = @(
    'Assimalign.Cohesion.Sdk'
    'Assimalign.Cohesion.Sdk.Web'
    'Assimalign.Cohesion.Sdk.Database'
)
$hasFabricSample = Test-Path -LiteralPath (Join-Path $SampleDirectory 'Fabric/BookStore.ResourceManager/BookStore.ResourceManager.csproj') -PathType Leaf
if ($hasFabricSample) {
    $sdkPackageId += 'Assimalign.Cohesion.Sdk.Fabric.Resources', 'Assimalign.Cohesion.Sdk.Fabric.ResourceManager'
}
$requiredPackageId = $sdkPackageId + @(
    'Assimalign.Cohesion.Core'
    'Assimalign.Cohesion.ObjectMapping'
    'Assimalign.Cohesion.App.Ref'
    "Assimalign.Cohesion.App.Runtime.$RuntimeIdentifier"
    'Assimalign.Cohesion.App.Web.Ref'
    "Assimalign.Cohesion.App.Web.Runtime.$RuntimeIdentifier"
    'Assimalign.Cohesion.App.Database.Ref'
    "Assimalign.Cohesion.App.Database.Runtime.$RuntimeIdentifier"
)
if ($hasFabricSample) {
    $requiredPackageId += 'Assimalign.Cohesion.Fabric', 'Assimalign.Cohesion.Fabric.Programs',
        'Assimalign.Cohesion.Fabric.ResourceManager.Provider', 'Assimalign.Cohesion.Fabric.Web'
}
$missingPackage = @(
    $requiredPackageId |
        Where-Object {
            -not (Test-Path -LiteralPath (Join-Path $packageDirectory "$($_).$Version.nupkg") -PathType Leaf)
        }
)
if ($missingPackage.Count -gt 0) {
    throw "SDK smoke feed is missing required packages: $($missingPackage -join ', ')."
}

# Ignore build output at every depth so stale generated files cannot satisfy or duplicate assertions.
foreach ($sampleFile in Get-ChildItem -LiteralPath $SampleDirectory -Recurse -File) {
    $relativePath = [System.IO.Path]::GetRelativePath($SampleDirectory, $sampleFile.FullName)
    if ($relativePath -match '(^|[\\/])(bin|obj)([\\/]|$)') {
        continue
    }

    $destination = Join-Path $workspace $relativePath
    New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
    Copy-Item -LiteralPath $sampleFile.FullName -Destination $destination -Force
}

$nugetPath = Join-Path $workspace 'NuGet.Config'
[xml] $nuget = Get-Content -LiteralPath $nugetPath -Raw
$localSource = @($nuget.configuration.packageSources.add) |
    Where-Object { $_.key -eq 'cohesion-smoke' } |
    Select-Object -First 1
if ($null -eq $localSource) {
    throw 'SdkSmoke NuGet.Config has no cohesion-smoke package source.'
}
$localSource.value = $packageDirectory
$nuget.Save($nugetPath)

& (Join-Path $PSScriptRoot 'New-SdkConsumerGlobalJson.ps1') `
    -PackageDirectory $packageDirectory `
    -Version $Version `
    -OutputDirectory $workspace `
    -SdkPackageId $sdkPackageId

$profiles = @(
    [pscustomobject]@{
        Name = 'SdkSmoke.App'
        ExpectedOutput = 'Cohesion SDK smoke: App:Assimalign.Cohesion.AppEnvironment'
        Analyzer = $false
    }
    [pscustomobject]@{
        Name = 'SdkSmoke.Web'
        ExpectedOutput = 'Cohesion SDK smoke: Web:Assimalign.Cohesion.AppEnvironment'
        Analyzer = $false
    }
    [pscustomobject]@{
        Name = 'SdkSmoke.Database'
        ExpectedOutput = 'Cohesion SDK smoke: Database:Assimalign.Cohesion.AppEnvironment'
        Analyzer = $false
    }
    [pscustomobject]@{
        Name = 'SdkSmoke.Analyzer'
        ExpectedOutput = 'Cohesion SDK smoke: Analyzer:UserMapper'
        Analyzer = $true
    }
)

$env:NUGET_PACKAGES = Join-Path $workspace '.nuget/packages'
$env:DOTNET_CLI_HOME = Join-Path $workspace '.dotnet'

foreach ($profile in $profiles) {
    $profileDirectory = Join-Path $workspace $profile.Name
    $projectPath = Join-Path $profileDirectory "$($profile.Name).csproj"

    Write-Host "::group::$($profile.Name) build"
    & dotnet build $projectPath --configuration Release --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "$($profile.Name) build failed with exit code $LASTEXITCODE."
    }
    Write-Host '::endgroup::'
}

$analyzerProfile = $profiles | Where-Object Analyzer | Select-Object -First 1
$analyzerDirectory = Join-Path $workspace $analyzerProfile.Name
$generated = @(
    Get-ChildItem `
        -LiteralPath (Join-Path $analyzerDirectory 'obj') `
        -Recurse `
        -Filter '*.MapperProfile.g.cs' `
        -File `
        -ErrorAction SilentlyContinue
)
if ($generated.Count -ne 1) {
    throw "MapperProfileGenerator produced $($generated.Count) *.MapperProfile.g.cs files; expected exactly one through the SDK package chain."
}
$generatedSource = Get-Content -LiteralPath $generated[0].FullName -Raw
if (-not $generatedSource.Contains('TryConfigureGenerated', [System.StringComparison]::Ordinal)) {
    throw "Generated mapper output '$($generated[0].FullName)' is missing TryConfigureGenerated."
}
Write-Host "Generated SDK output: $($generated[0].FullName)"

foreach ($profile in $profiles) {
    $profileDirectory = Join-Path $workspace $profile.Name
    $projectPath = Join-Path $profileDirectory "$($profile.Name).csproj"
    $publishDirectory = Join-Path $profileDirectory "publish/$RuntimeIdentifier"

    Write-Host "::group::$($profile.Name) self-contained publish"
    & dotnet publish `
        $projectPath `
        --configuration Release `
        --runtime $RuntimeIdentifier `
        --self-contained true `
        --output $publishDirectory `
        --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "$($profile.Name) publish failed with exit code $LASTEXITCODE."
    }
    Write-Host '::endgroup::'

    $appHostName = if ($IsWindows) { "$($profile.Name).exe" } else { $profile.Name }
    $appHost = Join-Path $publishDirectory $appHostName
    if (-not (Test-Path -LiteralPath $appHost -PathType Leaf)) {
        throw "$($profile.Name) apphost was not found at '$appHost'."
    }

    $output = (& $appHost | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) {
        throw "$($profile.Name) apphost exited with code $LASTEXITCODE."
    }
    if ($output -ne $profile.ExpectedOutput) {
        throw "$($profile.Name) output was '$output'; expected '$($profile.ExpectedOutput)'."
    }
    Write-Host "$($profile.Name) output asserted: $output"
}

if ($hasFabricSample) {
    Push-Location -LiteralPath (Join-Path $workspace 'Fabric')
    try {
        & (Join-Path $repositoryDirectory 'fixtures/SdkSmoke/Fabric/Verify.ps1') -SampleDirectory (Get-Location).Path
    }
    finally {
        Pop-Location
    }
}
Write-Host "SDK consumer smoke passed for $RuntimeIdentifier at version $Version."
