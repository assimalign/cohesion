#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string] $SampleDirectory = $PSScriptRoot
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$manager = Join-Path $SampleDirectory 'BookStore.ResourceManager/BookStore.ResourceManager.csproj'
$domain = Join-Path $SampleDirectory 'BookStore.Users.Resources/BookStore.Users.Resources.csproj'
$output = Join-Path $SampleDirectory "BookStore.Users.Resources/bin/$Configuration/net11.0"
$artifacts = Join-Path $SampleDirectory "BookStore.Users.Resources/obj/$Configuration/provider-smoke"
$publish = Join-Path $artifacts 'publish'
$images = Join-Path $SampleDirectory 'images.json'
$manifestName = 'BookStore.Users.Resources.fabric.json'

dotnet build $manager -c $Configuration --disable-build-servers
$lines = @(dotnet run --project $manager -c $Configuration --no-build --no-restore)
if (($lines -join '|') -ne 'tenants/bookstore/applications/users|users-api') {
    throw "Expected just the marked Users domain and its service. Received $lines"
}

$local = Get-Content -LiteralPath (Join-Path $output $manifestName) -Raw | ConvertFrom-Json
if ($local.scope -ne 'tenants/bookstore/applications/users' -or $local.definitions.Count -ne 1 -or
    $local.definitions[0].resource.properties.program.projectPath -ne '../BookStore.Users.Service/BookStore.Users.Service.csproj') {
    throw 'The build manifest does not describe the declared Users service.'
}

dotnet publish $domain -c $Configuration --no-restore --disable-build-servers "-p:CohesionProgramImagesFile=$images" -p:CohesionResourceManagerDeploymentUri= -o $publish
$remote = Get-Content -LiteralPath (Join-Path $publish $manifestName) -Raw | ConvertFrom-Json
if ($remote.scope -ne $local.scope -or $remote.definitions[0].resource.properties.program.image -ne 'registry.example.test/bookstore/users:1') {
    throw 'The published manifest does not contain the scoped Users image.'
}

dotnet pack $domain -c $Configuration --no-build --no-restore --disable-build-servers -o $artifacts -p:PackageVersion=1.0.0-smoke
$zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $artifacts 'BookStore.Users.Resources.1.0.0-smoke.nupkg'))
try {
    if (-not $zip.GetEntry("fabric/$manifestName") -or -not $zip.GetEntry('lib/net11.0/BookStore.Users.Resources.dll')) {
        throw 'The package is missing the domain library or its manifest.'
    }
}
finally {
    $zip.Dispose()
}
