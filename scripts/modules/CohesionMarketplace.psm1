# The public Gallery endpoint returns an empty extensions array for a missing listing.
# A failed request or malformed response must never reset the patch counter.
function Get-PublishedVersion {
    param([string] $Listing)

    $query = @{
        filters = @(@{
            criteria = @(@{ filterType = 7; value = $Listing })
            pageNumber = 1
            pageSize = 1
        })
        assetTypes = @()
        flags = 1 # IncludeVersions, including every target platform
    } | ConvertTo-Json -Depth 6 -Compress

    $request = @{
        Method = 'Post'
        Uri = 'https://marketplace.visualstudio.com/_apis/public/gallery/extensionquery'
        Headers = @{ Accept = 'application/json;api-version=7.1-preview.1' }
        ContentType = 'application/json'
        Body = $query
        ErrorAction = 'Stop'
    }
    try {
        $response = Invoke-RestMethod @request
    }
    catch {
        throw "Marketplace query for $Listing failed. $($_.Exception.Message)"
    }

    if ($response.results.Count -ne 1 -or $response.results[0].extensions -isnot [array]) {
        throw "Invalid Marketplace response for $Listing."
    }
    $extensions = $response.results[0].extensions
    if ($extensions.Count -eq 0) {
        Write-Host "$Listing has no published Marketplace listing."
        return
    }

    $extension = $extensions[0]
    $publisher, $name = $Listing.Split('.', 2)
    if ($extensions.Count -ne 1 -or $extension.publisher.publisherName -ne $publisher -or
        $extension.extensionName -cne $name -or $extension.versions -isnot [array]) {
        throw "Expected exactly one Marketplace listing with versions for $Listing."
    }

    foreach ($entry in $extension.versions) {
        # Existing VS listings can also have a fourth, CLR revision component.
        if ($entry.version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') {
            throw "Invalid Marketplace version '$($entry.version)' for $Listing."
        }
        [pscustomobject]@{
            Version = [version]::Parse($entry.version)
            Target = $entry.targetPlatform
        }
    }
}

function Resolve-CohesionMarketplaceVersion {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [string] $Listing,
        [Parameter(Mandatory)] [string] $CanonicalVersion
    )

    if ($CanonicalVersion -notmatch '^(?<line>(0|[1-9][0-9]*)\.(0|[1-9][0-9]*))\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$') {
        throw "Invalid canonical Cohesion version '$CanonicalVersion'."
    }
    $line = $Matches.line
    $patch = 0
    foreach ($entry in Get-PublishedVersion $Listing) {
        if ($entry.Version.ToString(2) -eq $line -and $entry.Version.Build -ge $patch) {
            $patch = $entry.Version.Build + 1
        }
    }
    if ($patch -gt 65534 -and $Listing -eq 'Assimalign.cohesion-visualstudio') {
        throw "Assembly version patch exhausted for $Listing $line."
    }
    if ($patch -gt [int]::MaxValue) {
        throw "Marketplace patch exhausted for $Listing $line."
    }
    "$line.$patch"
}

# Recheck after the environment approval. Only VS Code can add more targets at
# the selected version. A rerun skips an immutable target it has already uploaded.
function Test-CohesionMarketplaceAvailability {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [string] $Listing,
        [Parameter(Mandatory)] [version] $Version,
        [string] $Target
    )

    $available = $true
    foreach ($entry in Get-PublishedVersion $Listing) {
        if ($entry.Version -gt $Version -or (!$Target -and $entry.Version -eq $Version)) {
            throw "$Listing $Version must be newer than the published version $($entry.Version)."
        }
        if ($entry.Version -eq $Version -and $entry.Target -eq $Target) {
            Write-Host "$Listing $Version for $Target is already published. Skipping this target."
            $available = $false
        }
    }
    $available
}

Export-ModuleMember -Function Resolve-CohesionMarketplaceVersion, Test-CohesionMarketplaceAvailability
