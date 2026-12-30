<#
.SYNOPSIS
    Checks an editor preview before uploading or publishing the built archive.
    Supply Target for a platform-specific VS Code package. Visual Studio uses one dual-RID VSIX.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Path,
    [Parameter(Mandatory)] [ValidatePattern('^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$')] [string] $Version,
    [ValidateSet('linux-x64', 'linux-arm64', 'win32-x64', 'win32-arm64', 'darwin-x64', 'darwin-arm64')]
    [string] $Target
)

$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Path
if (!$Target -and $file.Length -gt 50MB) {
    throw "Visual Studio Marketplace preview exceeds 50 MB ($($file.Length) bytes)."
}

function Read-Entry([string] $Name) {
    $entry = $archive.GetEntry($Name)
    if (!$entry) { throw "Missing $Name in $Path." }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { $reader.ReadToEnd() }
    finally { $reader.Dispose() }
}

$archive = [IO.Compression.ZipFile]::OpenRead($file.FullName)
try {
    [xml] $manifest = Read-Entry 'extension.vsixmanifest'
    $metadata = $manifest.PackageManifest.Metadata
    $identity = $metadata.Identity
    if ($identity.Version -cne $Version) {
        throw "Expected VSIX version $Version in $Path, found '$($identity.Version)'."
    }
    if ($archive.Entries.FullName -match '(^|/)(node_modules/|node(\.exe)?$)') {
        throw "Unexpected Node toolchain in $Path."
    }

    $binary = 'Assimalign.Cohesion.Ide.Host'
    $expectedSchemas = @()
    if ($Target) {
        $package = Read-Entry 'extension/package.json' | ConvertFrom-Json
        if ($identity.Id -cne 'cohesion-vscode' -or $identity.Publisher -cne 'assimalign' -or
            $identity.TargetPlatform -cne $Target -or $package.name -cne $identity.Id -or
            $package.publisher -cne $identity.Publisher -or $package.version -cne $Version) {
            throw "Expected assimalign.cohesion-vscode $Version for $Target in both VSIX manifests."
        }
        $preRelease = @($metadata.Properties.Property | Where-Object Id -CEQ 'Microsoft.VisualStudio.Code.PreRelease')
        if ($package.preview -isnot [bool] -or !$package.preview -or $metadata.GalleryFlags -cnotmatch '\bPreview\b' -or
            $preRelease.Count -ne 1 -or $preRelease[0].Value -cne 'true') {
            throw "$Path must be packaged as a VS Code pre-release with preview enabled."
        }
        if ($Target.StartsWith('win32-')) { $binary += '.exe' }
        $expectedHosts = @("extension/bin/$binary")
    }
    else {
        if ($identity.Id -cne 'Assimalign.Cohesion.87acd82d-ea1e-4bcb-974d-afd93eb65103' -or
            $identity.Publisher -cne 'Assimalign' -or $metadata.Preview -cne 'true') {
            throw "$Path must be the Assimalign Cohesion Visual Studio preview."
        }
        $targets = $manifest.PackageManifest.Installation.InstallationTarget
        if (($targets.ProductArchitecture | Sort-Object) -join ',' -ne 'amd64,arm64') {
            throw "$Path must install on x64 and Arm64."
        }
        $directory = Join-Path $PSScriptRoot '../extensions/VisualStudio'
        $listing = Get-Content -LiteralPath "$directory/vs-publish.json" -Raw | ConvertFrom-Json
        if ($listing.publisher -cne $identity.Publisher -or $listing.identity.internalName -cne 'cohesion-visualstudio' -or
            !(Test-Path -LiteralPath "$directory/$($listing.overview)" -PathType Leaf)) {
            throw 'Expected the Assimalign.cohesion-visualstudio publish manifest and Marketplace overview.'
        }
        $expectedHosts = @("host/win-x64/$binary.exe", "host/win-arm64/$binary.exe")
        $expectedSchemas = @(
            '$Schemas/Assimalign.Cohesion.MSBuild.xsd'
            '$Schemas/Assimalign.Cohesion.MSBuild.Catalog.xml'
        )
    }

    $hosts = @($archive.Entries | Where-Object Name -Like 'Assimalign.Cohesion.Ide.Host*')
    if ($hosts.Count -ne $expectedHosts.Count) {
        throw "Unexpected set of IDE hosts in $Path."
    }
    foreach ($name in $expectedHosts + $expectedSchemas) {
        $entry = $archive.GetEntry($name)
        if (!$entry -or $entry.Length -eq 0) { throw "Missing or empty $name in $Path." }
    }
}
finally {
    $archive.Dispose()
}

Write-Host "Validated $($file.Name) $Version ($($file.Length) bytes), SHA256 $((Get-FileHash -LiteralPath $file.FullName).Hash)."
