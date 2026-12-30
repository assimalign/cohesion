#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0.0' }

BeforeAll {
    Import-Module (Join-Path $PSScriptRoot '../modules/CohesionMarketplace.psm1') -Force
    $code = 'assimalign.cohesion-vscode'
    $vs = 'Assimalign.cohesion-visualstudio'
}

AfterAll {
    Remove-Module CohesionMarketplace
}

Describe 'Marketplace previews' {
    BeforeEach {
        $extension = @{
            publisher = @{ publisherName = 'Assimalign' }
            extensionName = 'cohesion-vscode'
            versions = @(
                @{ version = '10.0.300' }
                @{ version = '11.0.10'; targetPlatform = 'linux-x64' }
                @{ version = '11.0.9'; targetPlatform = 'linux-arm64' }
                @{ version = '11.0.9'; targetPlatform = 'win32-x64' }
            )
        }
        $result = @{ extensions = @($extension) }
        Mock Invoke-RestMethod -ModuleName CohesionMarketplace { @{ results = @($result) } }
    }

    It 'starts a missing listing at zero using an anonymous exact-name query' {
        $result.extensions = @()
        Resolve-CohesionMarketplaceVersion $vs '11.0.4-preview.1' | Should -Be '11.0.0'
        Should -Invoke Invoke-RestMethod -ModuleName CohesionMarketplace -Times 1 -Exactly -ParameterFilter {
            $query = $Body | ConvertFrom-Json
            $Method -eq 'Post' -and !$Headers.Authorization -and $query.flags -eq 1 -and
                $query.filters[0].criteria[0].filterType -eq 7 -and
                $query.filters[0].criteria[0].value -eq 'Assimalign.cohesion-visualstudio'
        }
    }

    It 'selects the numeric maximum across all targets, including a partial publication' {
        Resolve-CohesionMarketplaceVersion $code '11.0.2-rc.7' | Should -Be '11.0.11'
        Resolve-CohesionMarketplaceVersion $code '11.1.0' | Should -Be '11.1.0'
    }

    It 'uses the third component of a VS version and refuses to overflow the CLR build number' {
        $extension.extensionName = 'cohesion-visualstudio'
        $extension.versions = @(@{ version = '11.0.8.21' })
        Resolve-CohesionMarketplaceVersion $vs '11.0.0' | Should -Be '11.0.9'
        $extension.versions = @(@{ version = '11.0.65534' })
        { Resolve-CohesionMarketplaceVersion $vs '11.0.0' } | Should -Throw '*exhausted*'
    }

    It 'fails closed on an unavailable gallery, missing data or a mismatched listing' {
        { Resolve-CohesionMarketplaceVersion $vs '11.0.0' } | Should -Throw '*exactly one*'
        $result.extensions = @($extension, $extension)
        { Resolve-CohesionMarketplaceVersion $code '11.0.0' } | Should -Throw '*exactly one*'
        $result.extensions = $null
        { Resolve-CohesionMarketplaceVersion $code '11.0.0' } | Should -Throw '*Invalid Marketplace response*'
        Mock Invoke-RestMethod -ModuleName CohesionMarketplace { throw 'Service unavailable' }
        { Resolve-CohesionMarketplaceVersion $code '11.0.0' } | Should -Throw '*query*failed*'
    }

    It 'skips a published platform on retry and rejects stale or duplicate VS releases' {
        Test-CohesionMarketplaceAvailability $code '11.0.10' 'linux-x64' | Should -BeFalse
        Test-CohesionMarketplaceAvailability $code '11.0.10' 'linux-arm64' | Should -BeTrue
        { Test-CohesionMarketplaceAvailability $code '11.0.9' 'darwin-x64' } | Should -Throw '*newer*'
        $extension.extensionName = 'cohesion-visualstudio'
        { Test-CohesionMarketplaceAvailability $vs '11.0.10' } | Should -Throw '*newer*'
        Test-CohesionMarketplaceAvailability $vs '11.0.11' | Should -BeTrue
    }
}

Describe 'Marketplace VSIX checks' {
    BeforeAll {
        $check = Join-Path $PSScriptRoot '../Test-CohesionVsix.ps1'
        function New-TestVsix([hashtable] $Files) {
            $path = Join-Path $TestDrive "$([guid]::NewGuid()).vsix"
            $archive = [IO.Compression.ZipFile]::Open($path, 'Create')
            try {
                foreach ($name in $Files.Keys) {
                    $writer = [IO.StreamWriter]::new($archive.CreateEntry($name).Open())
                    try { $writer.Write($Files[$name]) }
                    finally { $writer.Dispose() }
                }
            }
            finally { $archive.Dispose() }
            $path
        }

        $visualStudioFiles = @{
            'extension.vsixmanifest' = @'
<PackageManifest xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
  <Metadata>
    <Identity Id="Assimalign.Cohesion.87acd82d-ea1e-4bcb-974d-afd93eb65103" Publisher="Assimalign" Version="11.0.3"/>
    <Preview>true</Preview>
  </Metadata>
  <Installation>
    <InstallationTarget><ProductArchitecture>amd64</ProductArchitecture></InstallationTarget>
    <InstallationTarget><ProductArchitecture>arm64</ProductArchitecture></InstallationTarget>
  </Installation>
</PackageManifest>
'@
            'host/win-x64/Assimalign.Cohesion.Ide.Host.exe' = 'x64'
            'host/win-arm64/Assimalign.Cohesion.Ide.Host.exe' = 'arm64'
            '$Schemas/Assimalign.Cohesion.MSBuild.xsd' = '<schema />'
            '$Schemas/Assimalign.Cohesion.MSBuild.Catalog.xml' = '<SchemaCatalog />'
        }
    }

    It 'requires the preview flag, three-component stamp and both Visual Studio hosts' {
        & $check -Path (New-TestVsix $visualStudioFiles) -Version '11.0.3'
        $files = $visualStudioFiles.Clone()
        $manifest = $files['extension.vsixmanifest']
        $files['extension.vsixmanifest'] = $manifest.Replace('11.0.3', '11.0.3.0')
        { & $check -Path (New-TestVsix $files) -Version '11.0.3' } | Should -Throw '*Expected VSIX version*'
        $files['extension.vsixmanifest'] = $manifest.Replace('true', 'false')
        { & $check -Path (New-TestVsix $files) -Version '11.0.3' } | Should -Throw '*preview*'
        $files['extension.vsixmanifest'] = $manifest
        $files.Remove('host/win-arm64/Assimalign.Cohesion.Ide.Host.exe')
        { & $check -Path (New-TestVsix $files) -Version '11.0.3' } | Should -Throw '*IDE hosts*'
    }

    It 'requires a nonempty <Name> at the root of the Visual Studio schema folder' -ForEach @(
        @{ Name = 'Assimalign.Cohesion.MSBuild.xsd' }
        @{ Name = 'Assimalign.Cohesion.MSBuild.Catalog.xml' }
    ) {
        $files = $visualStudioFiles.Clone()
        $path = '$Schemas/' + $Name
        $files.Remove($path)
        { & $check -Path (New-TestVsix $files) -Version '11.0.3' } | Should -Throw "*$path*"
        $files['$Schemas/Schemas/' + $Name] = $visualStudioFiles[$path]
        { & $check -Path (New-TestVsix $files) -Version '11.0.3' } | Should -Throw "*$path*"
        $files[$path] = ''
        { & $check -Path (New-TestVsix $files) -Version '11.0.3' } | Should -Throw "*$path*"
    }

    It 'checks the VS Code target and requires a pre-release property in addition to preview' {
        $files = @{
            'extension.vsixmanifest' = @'
<PackageManifest xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
  <Metadata>
    <Identity Id="cohesion-vscode" Publisher="assimalign" Version="11.0.3" TargetPlatform="linux-arm64"/>
    <GalleryFlags>Public Preview</GalleryFlags>
    <Properties><Property Id="Microsoft.VisualStudio.Code.PreRelease" Value="true"/></Properties>
  </Metadata>
</PackageManifest>
'@
            'extension/package.json' = '{"name":"cohesion-vscode","publisher":"assimalign","version":"11.0.3","preview":true}'
            'extension/bin/Assimalign.Cohesion.Ide.Host' = 'arm64'
        }
        $path = New-TestVsix $files
        & $check -Path $path -Version '11.0.3' -Target linux-arm64
        { & $check -Path $path -Version '11.0.3' -Target linux-x64 } | Should -Throw '*linux-x64*'
        $files['extension.vsixmanifest'] = $files['extension.vsixmanifest'].Replace('true', 'false')
        { & $check -Path (New-TestVsix $files) -Version '11.0.3' -Target linux-arm64 } | Should -Throw '*pre-release*'
    }
}
