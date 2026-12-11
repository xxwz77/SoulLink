#requires -Version 7
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PWD 'artifacts/windows-release'),
    [string]$Tag,
    [string]$WindowsUpdateSourceFile,
    [string]$ExperimentalQqPackageDirectory,
    [string]$RemoteClientReleaseFile,
    [switch]$ValidateNotesOnly
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$output = [IO.Path]::GetFullPath($OutputDirectory)
$sourceFile = if ($WindowsUpdateSourceFile) { [IO.Path]::GetFullPath($WindowsUpdateSourceFile) } else { $null }
$work = $null

function Build-Package([string]$Project, [string]$Destination, [string[]]$Additional = @()) {
    dotnet publish $Project -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o $Destination --nologo @Additional
    if ($LASTEXITCODE -ne 0) { throw "构建失败 $Project" }
}

function Get-Version([string]$Project, [string]$Property = 'Version') {
    $value = (& dotnet msbuild $Project "-getProperty:$Property" -nologo | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $value -cnotmatch '^\d+\.\d+\.\d+$') { throw "版本无效 $Project $Property" }
    return $value
}

function Assert-ReleaseNotes([string]$Path, [string]$Version) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "缺少更新说明 $Path" }
    $markdown = (Get-Content -LiteralPath $Path -Raw -Encoding utf8) -replace '(?s)<!--.*?-->', ''
    $sections = [regex]::Matches($markdown, '(?m)^##[ \t]+(.+?)[ \t]*\r?$')
    $expected = "v$Version"
    $matching = @($sections | Where-Object { $_.Groups[1].Value -ceq $expected })
    if ($matching.Count -ne 1 -or $sections[0].Groups[1].Value -cne $expected) {
        throw "请在 $Path 顶部添加唯一的「## $expected」版本章节，保留已有历史。"
    }

    $start = $sections[0].Index + $sections[0].Length
    $end = if ($sections.Count -gt 1) { $sections[1].Index } else { $markdown.Length }
    $content = $markdown.Substring($start, $end - $start) -split '\r?\n' | Where-Object {
        $line = $_.Trim() -replace '^(?:[-*+]|\d+\.)[ \t]+', ''
        $line = $line -replace '[*_`~]', ''
        $line -match '[\p{L}\p{N}]' -and $line -notmatch '^(?:#|>).*|^(?:TODO|TBD|待补充|待填写)[\p{P}\s]*$'
    }
    if (-not $content) { throw "$Path 的 $expected 章节需要填写本版实际更新内容。" }
}

function Copy-Required([string]$Source, [string]$Target) {
    if (-not (Test-Path -LiteralPath $Source -PathType Leaf) -or (Get-Item -LiteralPath $Source).Length -le 0) {
        throw "缺少构建文件 $Source"
    }
    Copy-Item -LiteralPath $Source -Destination $Target
}

function Build-TpmEnrollment([string]$Stage) {
    $go = if ($env:SOULLINK_GO_EXE) { $env:SOULLINK_GO_EXE } else { (Get-Command go -ErrorAction Stop).Source }
    $binary = Join-Path $Stage 'tools/SoulLink.TpmEnrollment.exe'
    $licenses = Join-Path $Stage 'licenses/TPM'
    New-Item -ItemType Directory $licenses -Force | Out-Null
    Push-Location (Join-Path $root 'tools/tpm-enrollment')
    try {
        & $go build -mod=readonly -trimpath -ldflags '-s -w' -o $binary .
        if ($LASTEXITCODE -ne 0) { throw '设备注册工具构建失败。' }
        foreach ($module in 'github.com/google/go-attestation','github.com/google/go-tpm','golang.org/x/sys') {
            $directory = (& $go list -mod=readonly -m -f '{{.Dir}}' $module | Out-String).Trim()
            if ($LASTEXITCODE -ne 0 -or !$directory) { throw "无法定位依赖许可证 $module" }
            $notice = Join-Path $licenses (($module -replace '/', '-') + '.txt')
            Copy-Required (Join-Path $directory 'LICENSE') $notice
            (Get-Item -LiteralPath $notice).IsReadOnly = $false
        }
        $goRoot = (& $go env GOROOT | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or !$goRoot) { throw '无法定位 Go 许可证。' }
        Copy-Required (Join-Path $goRoot 'LICENSE') (Join-Path $licenses 'Go.txt')
    } finally { Pop-Location }
}

function Compress-ReleaseArchive([string]$Stage, [string]$Destination) {
    $entries = @(Get-ChildItem -LiteralPath $Stage | Where-Object Name -ne 'LOG')
    Compress-Archive -LiteralPath $entries.FullName -DestinationPath $Destination -CompressionLevel Optimal -Force
}

function Assert-Version([string]$Path, [string]$Name, [string]$Version) {
    $info = (Get-Item -LiteralPath $Path).VersionInfo
    if ($info.OriginalFilename -cne "$Name.dll" -or $info.FileVersion -cne "$Version.0") {
        throw "程序标识或版本错误 $Path"
    }
}

function Write-WindowsUpdateSource([string]$InputFile, [string]$Destination) {
    $settings = Get-Content -LiteralPath $InputFile -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
    [uri]$endpoint = $null
    if ($settings -isnot [System.Collections.IDictionary] -or $settings.Count -ne 1 -or $settings.endpoint -isnot [string] -or
        ![Uri]::TryCreate($settings.endpoint, [UriKind]::Absolute, [ref]$endpoint) -or
        $endpoint.Scheme -ne 'https' -or !$endpoint.Host -or $endpoint.UserInfo -or
        $endpoint.AbsolutePath -ne '/' -or $endpoint.Query -or $endpoint.Fragment) {
        throw '默认更新源配置必须只包含 HTTPS 根地址。'
    }
    @{ endpoint = $endpoint.AbsoluteUri } | ConvertTo-Json -Compress | Set-Content -LiteralPath $Destination -Encoding utf8NoBOM
}

Push-Location $root
try {
    $version = Get-Version SoulLink.csproj
    if ($Tag -and $Tag -cne "v$version") { throw "标签应为 v$version" }
    $notes = 'docs/RELEASE-NOTES.md'
    Assert-ReleaseNotes $notes $version
    if ($ValidateNotesOnly) {
        Write-Host "已核对 v$version 更新说明及历史文件。"
        return
    }
    $agentVersion = Get-Version Agent/SoulLink.Agent.csproj
    $brokerVersion = Get-Version Agent/SoulLink.Broker.csproj
    if ((Get-Version SoulLink.csproj AgentVersion) -ne $agentVersion) { throw '主程序和代理的版本要求不一致' }
    $work = [IO.Directory]::CreateTempSubdirectory('SoulLink-Release-')
    $core = Join-Path $work.FullName 'core'
    $client = Join-Path $work.FullName 'client'
    $agent = Join-Path $work.FullName 'agent'
    $broker = Join-Path $work.FullName 'broker'
    $built = Join-Path $work.FullName 'tools'
    New-Item -Type Directory $core, $agent, $broker, $built, "$core/tools", "$core/docs", $output -Force | Out-Null

    Build-Package SoulLink.csproj $client @('-f', 'net11.0-windows10.0.26100.0', '-p:BuildReleaseTools=false')
    Build-Package Agent/SoulLink.Agent.csproj "$built/agent" @('-p:BaseIntermediateOutputPath=obj/agent-release/')
    Build-Package Agent/SoulLink.Broker.csproj "$built/broker" @('-p:BaseIntermediateOutputPath=obj/broker-release/')
    Build-Package tools/updater/SoulLink.Updater.csproj "$built/updater"
    Build-Package tools/rescue/Rescue.csproj "$built/rescue"
    Build-Package tools/watchdog/SoulLink.Watchdog.csproj "$built/watchdog"
    Build-Package tools/broker-setup/SoulLink.BrokerSetup.csproj "$built/broker-setup"
    Build-Package tools/taskedit/SoulLink.TaskEdit.csproj "$built/taskedit"

    Assert-Version "$client/SoulLink.exe" SoulLink $version
    Assert-Version "$built/agent/SoulLink.Agent.exe" SoulLink.Agent $agentVersion
    Assert-Version "$built/broker/SoulLink.Broker.exe" SoulLink.Broker $brokerVersion
    foreach ($name in 'SoulLink.exe','SoulLink.Agent.required.version','Microsoft.Windows.SDK.NET.dll','WinRT.Runtime.dll') {
        Copy-Required "$client/$name" $core
    }
    Get-ChildItem -LiteralPath $client -File | Where-Object {
        $_.Name -match '^(Vortice\..+|SharpGen\..+|Microsoft\.Windows\.UI\.Xaml|e_sqlite3)\.dll$'
    } | ForEach-Object { Copy-Required $_.FullName $core }
    Copy-Required 'tools/7za/7za.exe' "$core/tools"
    Build-TpmEnrollment $core
    Copy-Required 'README.md' "$core/docs"
    Copy-Required 'THIRD-PARTY-NOTICES.txt' "$core/docs"
    New-Item -ItemType Directory -Path "$core/licenses/WebView2" -Force | Out-Null
    foreach ($notice in 'LICENSE.txt','NOTICE.txt') {
        Copy-Required "$client/licenses/WebView2/$notice" "$core/licenses/WebView2"
    }
    Copy-Required 'scripts/check-runtime.ps1' "$core/tools"
    Set-Content -LiteralPath "$core/tools/SoulLink.InstallLayout.version" -Value '1' -Encoding ascii
    Copy-Required 'docs/web-index.html' $core
    if ($RemoteClientReleaseFile) {
        $standaloneRepository = Join-Path $core 'remote-client-repository'
        [void][IO.Directory]::CreateDirectory($standaloneRepository)
        Copy-Required ([IO.Path]::GetFullPath($RemoteClientReleaseFile)) (Join-Path $standaloneRepository 'release.json')
    }
    if ($sourceFile) { Write-WindowsUpdateSource $sourceFile (Join-Path $core 'windows-update-source.json') }
    if ($ExperimentalQqPackageDirectory) {
        if (([version]$version).Build -le 0) { throw '测试模块只能随补丁测试版分发。' }
        $offerFile = Join-Path $ExperimentalQqPackageDirectory 'offer.json'
        $moduleFile = Get-Item -LiteralPath (Join-Path $ExperimentalQqPackageDirectory 'package.zip')
        $offer = Get-Content -LiteralPath $offerFile -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
        if ($offer.id -cne 'qq-bot' -or !$offer.signature -or !$offer.presentationSignature -or
            [version]$offer.minimumHostVersion -gt [version]$version -or
            $offer.size -ne $moduleFile.Length -or $offer.sha256 -ine (Get-FileHash -LiteralPath $moduleFile.FullName).Hash) {
            throw '随包测试模块与发布条目不匹配。'
        }
        $moduleFolder = Join-Path $core 'experimental-modules/qq-bot'
        [void][IO.Directory]::CreateDirectory($moduleFolder)
        Copy-Required $offerFile $moduleFolder
        Copy-Required $moduleFile.FullName $moduleFolder
    }
    Copy-Required "$built/updater/SoulLink.Updater.exe" $core
    Copy-Required "$built/rescue/sl-rescue.exe" "$core/tools"
    Copy-Required "$built/watchdog/sl-watchdog.exe" "$core/tools"
    Copy-Required "$client/tools/SoulLink.RdpFileDrop.exe" "$core/tools"
    Copy-Required "$client/tools/SoulLink.SafeShell.exe" "$core/tools"
    New-Item -ItemType Directory -Path "$core/community-runner" -Force | Out-Null
    foreach ($name in 'SoulLink.CommunityRunner.exe','SoulLink.CommunityRunner.dll','SoulLink.CommunityRunner.deps.json','SoulLink.CommunityRunner.runtimeconfig.json','SoulLink.ModuleSdk.dll') {
        Copy-Required "$client/community-runner/$name" "$core/community-runner"
    }
    Copy-Required "$built/taskedit/SoulLink.TaskEdit.exe" $core
    Copy-Required "$built/taskedit/SoulLink.TaskEdit.version" $core
    Copy-Required "$built/broker-setup/SoulLink.BrokerSetup.exe" "$core/tools"
    Copy-Required "$built/agent/SoulLink.Agent.exe" $agent
    Copy-Required "$built/agent/SoulLink.Agent.version" $agent
    $manualAgent = Join-Path $agent '手动代理'
    New-Item -ItemType Directory -Path $manualAgent | Out-Null
    Copy-Required "$built/agent/SoulLink.Agent.exe" $manualAgent
    Copy-Required "$built/agent/SoulLink.Agent.version" $manualAgent
    Copy-Required 'docs/manual-agent.txt' (Join-Path $manualAgent '使用说明.txt')
    Copy-Required 'scripts/check-lan-agent.cmd' (Join-Path $manualAgent '检查连接.cmd')
    Copy-Required 'THIRD-PARTY-NOTICES.txt' $manualAgent
    Copy-Required "$built/broker/SoulLink.Broker.exe" $broker

    $assets = [ordered]@{
        "update-$version.zip" = $core
        "agent-$agentVersion.zip" = $agent
        "broker-$brokerVersion.zip" = $broker
    }
    foreach ($name in $assets.Keys) {
        Compress-ReleaseArchive $assets[$name] (Join-Path $output $name)
    }

    Get-ChildItem -LiteralPath $agent, $broker | Copy-Item -Destination $core -Recurse
    $full = "SoulLink-$version-win-x64.zip"
    Compress-ReleaseArchive $core (Join-Path $output $full)
    foreach ($name in @($assets.Keys) + $full) {
        $file = Get-Item -LiteralPath (Join-Path $output $name)
        Write-Host "$($file.Name)  $($file.Length) bytes"
    }
    Copy-Required $notes $output
}
finally {
    Pop-Location
    if ($null -ne $work -and $work.Parent.FullName -eq [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) -and
        $work.Name.StartsWith('SoulLink-Release-', [StringComparison]::Ordinal)) { $work.Delete($true) }
}
