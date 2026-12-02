#requires -Version 7
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$workspace = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$temp = [IO.Directory]::CreateTempSubdirectory('SoulLink-CommunitySdk-')

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed ($LASTEXITCODE)." }
}

try {
    $feed = $temp.CreateSubdirectory('feed').FullName
    $emptyFeed = $temp.CreateSubdirectory('empty-feed').FullName
    $hive = $temp.CreateSubdirectory('template-hive').FullName
    $packages = $temp.CreateSubdirectory('packages').FullName
    $module = Join-Path $temp.FullName 'Example.TaskStatus'
    $output = Join-Path $temp.FullName 'module-output'
    $package = Join-Path $temp.FullName 'example-task-status.zip'
    $sdk = Join-Path $workspace 'ModuleSdk/SoulLink.ModuleSdk/SoulLink.ModuleSdk.csproj'
    $templates = Join-Path $workspace 'ModuleSdk/Templates/SoulLink.ModuleTemplates.csproj'
    $packTool = Join-Path $workspace 'tools/module-repository/SoulLink.ModuleRepository.csproj'
    $build = Join-Path $temp.FullName 'build'
    $sample = Join-Path $workspace 'ModuleSdk/Samples/StatusExample'

    Push-Location $sample
    try {
        Invoke-Dotnet pack $sdk -c Release -o $feed --artifacts-path "$build/sdk" '-p:TargetFrameworks=net11.0' "-p:RestoreSources=$emptyFeed" "-p:RestorePackagesPath=$packages" '-p:NuGetAudit=false' --nologo -v q
        Invoke-Dotnet pack $templates -c Release -o $feed --artifacts-path "$build/templates" "-p:RestoreSources=$emptyFeed" "-p:RestorePackagesPath=$packages" '-p:NuGetAudit=false' --nologo -v q
        Invoke-Dotnet new install (Join-Path $feed 'SoulLink.ModuleTemplates.1.0.0.nupkg') --debug:custom-hive $hive
        Invoke-Dotnet new soullink-module --name Example.TaskStatus --moduleId example-task-status --output $module --debug:custom-hive $hive
    }
    finally { Pop-Location }

    Push-Location $module
    try {
        Invoke-Dotnet restore --source $feed --packages $packages '-p:NuGetAudit=false' --nologo -v q
        Invoke-Dotnet build --no-restore -c Release -o $output --nologo -v q
        $result = (Invoke-Dotnet (Join-Path $output 'Example.TaskStatus.dll')) -join "`n"
        if ($result -notmatch '收到完成事件\s+0[\s\S]*收到完成事件\s+1' -or
            $result -notmatch '最近任务\s+模拟任务' -or $result -notmatch '结果\s+成功') {
            throw "The generated module did not report the expected task event.`n$result"
        }
    }
    finally { Pop-Location }

    $toolOutput = Join-Path $build 'pack-tool'
    Invoke-Dotnet build $packTool -c Release -o $toolOutput --artifacts-path "$build/tool-artifacts" '-p:TargetFrameworks=net11.0' "-p:RestoreSources=$emptyFeed" "-p:RestorePackagesPath=$packages" '-p:NuGetAudit=false' --nologo -v q
    $tool = Join-Path $toolOutput 'SoulLink.ModuleRepository.dll'
    Invoke-Dotnet $tool pack $output $package
    $inspection = (Invoke-Dotnet $tool inspect $package) | ConvertFrom-Json
    $hash = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
    if ($inspection.manifest.id -ne 'example-task-status' -or
        $inspection.manifest.entryAssembly -ne 'Example.TaskStatus.dll' -or
        $inspection.size -ne (Get-Item -LiteralPath $package).Length -or
        $inspection.sha256 -ne $hash) {
        throw 'The package inspection did not match the generated module.'
    }
    Write-Host 'PASS SDK packages, template creation, local task event and package inspection.'
}
finally {
    $tempParent = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($temp.Parent.FullName -eq $tempParent -and $temp.Name.StartsWith('SoulLink-CommunitySdk-', [StringComparison]::Ordinal)) {
        $temp.Delete($true)
    }
}
