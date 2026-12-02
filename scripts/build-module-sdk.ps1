#requires -Version 7
[CmdletBinding()]
param(
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$workspace = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (!$OutputDirectory) { $OutputDirectory = Join-Path $workspace 'artifacts' }
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$sdkProject = Join-Path $workspace 'ModuleSdk/SoulLink.ModuleSdk/SoulLink.ModuleSdk.csproj'
$templateProject = Join-Path $workspace 'ModuleSdk/Templates/SoulLink.ModuleTemplates.csproj'
$toolProject = Join-Path $workspace 'tools/module-repository/SoulLink.ModuleRepository.csproj'
$sampleSource = Join-Path $workspace 'ModuleSdk/Samples/StatusExample'

function Invoke-Dotnet {
    & dotnet @args | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed ($LASTEXITCODE)." }
}

$temp = [IO.Directory]::CreateTempSubdirectory('SoulLink-ModuleSdk-')
$temporaryArchive = $null
Push-Location $sampleSource
try {
    $version = & dotnet msbuild $sdkProject -nologo -getProperty:PackageVersion
    if ($LASTEXITCODE -ne 0 -or $version -notmatch '^\d+\.\d+\.\d+$') {
        throw 'Could not read the SDK package version. Install the .NET 11 SDK before building.'
    }

    $stage = $temp.CreateSubdirectory('sdk')
    $feed = $stage.CreateSubdirectory('packages').FullName
    $tool = $stage.CreateSubdirectory('tools').FullName
    $sample = $stage.CreateSubdirectory('samples/StatusExample').FullName
    Invoke-Dotnet pack $sdkProject -c Release -o $feed --artifacts-path (Join-Path $temp.FullName 'sdk-build')
    Invoke-Dotnet pack $templateProject -c Release -o $feed --artifacts-path (Join-Path $temp.FullName 'template-build')
    foreach ($package in "SoulLink.ModuleSdk.$version.nupkg", "SoulLink.ModuleTemplates.$version.nupkg") {
        if (!(Test-Path -LiteralPath (Join-Path $feed $package) -PathType Leaf)) {
            throw "Missing SDK package $package."
        }
    }

    $toolBuild = Join-Path $temp.FullName 'author-tool'
    Invoke-Dotnet publish $toolProject -c Release -o $toolBuild --artifacts-path (Join-Path $temp.FullName 'tool-build') '-p:UseAppHost=false'
    foreach ($file in 'SoulLink.ModuleRepository.dll', 'SoulLink.ModuleRepository.deps.json',
                      'SoulLink.ModuleRepository.runtimeconfig.json', 'SoulLink.ModuleSdk.dll') {
        Copy-Item -LiteralPath (Join-Path $toolBuild $file) -Destination $tool
    }

    foreach ($file in 'global.json', 'module.json', 'Program.cs', 'SoulLink.StatusExample.csproj', 'StatusExampleModule.cs') {
        Copy-Item -LiteralPath (Join-Path $sampleSource $file) -Destination $sample
    }
    Copy-Item -LiteralPath (Join-Path $sampleSource 'global.json') -Destination $stage.FullName
    Copy-Item -LiteralPath (Join-Path $workspace 'docs/COMMUNITY-MODULE-SDK.md') -Destination (Join-Path $stage.FullName 'README.md')
    Copy-Item -LiteralPath (Join-Path $workspace 'ModuleSdk/README.en.md') -Destination $stage.FullName

    [void] [IO.Directory]::CreateDirectory($OutputDirectory)
    $name = "SoulLink-Module-SDK-$version.zip"
    $archive = Join-Path $OutputDirectory $name
    $temporaryArchive = Join-Path $OutputDirectory ".$name.$([Guid]::NewGuid().ToString('N')).tmp"
    [IO.Compression.ZipFile]::CreateFromDirectory($stage.FullName, $temporaryArchive)
    [IO.File]::Move($temporaryArchive, $archive, $true)
    Write-Output $archive
}
finally {
    Pop-Location
    if ($temporaryArchive) { [IO.File]::Delete($temporaryArchive) }
    $tempParent = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($temp.Parent.FullName -eq $tempParent -and $temp.Name.StartsWith('SoulLink-ModuleSdk-', [StringComparison]::Ordinal)) {
        $temp.Delete($true)
    }
}
