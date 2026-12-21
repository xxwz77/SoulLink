#requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $BgiRoot,
    [Parameter(Mandatory)][string] $SoulLinkHostAssembly,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $AuthorKey,
    [Parameter(Mandatory)][string] $ReviewedMinimap,
    [string] $ReviewedPotRoutes
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$hostDll = (Resolve-Path -LiteralPath $SoulLinkHostAssembly).Path
$source = (Resolve-Path -LiteralPath $BgiRoot).Path
if ([Reflection.AssemblyName]::GetAssemblyName($hostDll).Version -lt [version]'7.5.8') {
    throw '需要 SoulLink 7.5.8 或更高版本的宿主程序集。'
}
if ($AuthorKey) { $key = (Resolve-Path -LiteralPath $AuthorKey).Path }
# Never include files left over from other builds in a signed package.
if (Test-Path -LiteralPath $OutputDirectory) { throw '请指定新的输出目录。' }
$relativeOutput = [IO.Path]::GetRelativePath($source, [IO.Path]::GetFullPath($OutputDirectory))
if (![IO.Path]::IsPathFullyQualified($relativeOutput) -and $relativeOutput -ne '..' -and
    !$relativeOutput.StartsWith('..' + [IO.Path]::DirectorySeparatorChar)) {
    throw '输出目录须位于 BetterGI 资源目录之外。'
}
$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$build = Join-Path $out 'build'
$stage = Join-Path $out 'game-automation'
$modules = [ordered]@{
    'game-automation' = 'GameAutomation'
    'executor-maps' = 'ExecutorMaps'
    'gathering' = 'Gathering'
    'coop-pots' = 'CoopPots'
    'coop-dogfood' = 'CoopDogfood'
}
$worker = Join-Path $build 'verified/worker'
$common = @('-c', 'Release', '--artifacts-path', $build, '-v:q')
function Invoke-SeatBuild {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "构建或离线验证失败，退出码 $LASTEXITCODE。" }
}

Invoke-SeatBuild build "$root/tools/coop-seat-pack" @common -o "$build/assets"
$assetArgs = @("$build/assets/SeatAssets.dll", $source, $worker)
if (!$ReviewedPotRoutes) { $ReviewedPotRoutes = "$root/bgi-scripts/AAA_联机罐子/assets/routes" }
$assetArgs += (Resolve-Path -LiteralPath $ReviewedPotRoutes).Path
Invoke-SeatBuild @assetArgs
$patch = (Resolve-Path -LiteralPath $ReviewedMinimap).Path
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $patch).Hash -ne '93C40DA0F21D0DE7200E6CF154CF845588459ECDAF206761C965FF5B1676BD64') {
    throw '地图补丁与已核对的地形及地下层资源不一致。'
}
Copy-Item -LiteralPath $patch -Destination "$worker/Assets/Map/Teyvat/PotsMinimap.zip"
Invoke-SeatBuild publish "$root/tools/coop-seat-worker" @common -o $worker
Invoke-SeatBuild build "$root/tools/coop-coordinator" @common -o "$build/coordinator"
Copy-Item -Path "$build/coordinator/SoulLink.Coordinator.*" -Destination $worker
Invoke-SeatBuild "$worker/SoulLink.Worker.dll" --verify
Invoke-SeatBuild "$worker/SoulLink.Coordinator.dll" --verify-shared
foreach ($id in $modules.Keys) {
    $name = $modules[$id]
    Invoke-SeatBuild build "$root/Plugins/$name" @common "-p:SoulLinkHostAssembly=$hostDll" "-p:SeatAssetRoot=$worker" -o "$build/$name"
    New-Item -ItemType Directory -Path "$out/$id" | Out-Null
    Copy-Item -LiteralPath "$build/$name/SoulLink.$name.Plugin.dll" -Destination "$out/$id/plugin.dll"
}
Invoke-SeatBuild build "$root/tools/coop-guest-check" @common -o "$build/guest-check"
Invoke-SeatBuild "$build/guest-check/SoulLink.GuestCheck.dll" "$build/CoopDogfood/SoulLink.CoopDogfood.Plugin.dll"
# Stage a clean executor, keeping verified sources intact for offline checks.
foreach ($file in Get-ChildItem -LiteralPath $worker -File -Recurse) {
    $leaf = [IO.Path]::GetRelativePath($worker, $file.FullName).Replace('\','/')
    if ($leaf -match '^(Assets/Map/|Assets/routes/|User/JsScript/ArtifactsGroupPurchasing/assets/ArtifactsPath/|GameTask/AutoTrackPath/Assets/tp\.json$)') { continue }
    $destination = Join-Path "$stage/worker" $leaf
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
    Copy-Item -LiteralPath $file.FullName -Destination $destination
}
$checks = @("$build/check/SeatCheck.dll", "$worker/SoulLink.Worker.exe", "$build/CoopDogfood/SoulLink.CoopDogfood.Plugin.dll")
Invoke-SeatBuild build "$root/tools/coop-seat-check" @common "-p:SoulLinkHostAssembly=$hostDll" -o "$build/check"
if ($AuthorKey) {
    Invoke-SeatBuild build "$root/tools/module-repository" @common -o "$build/review"
    foreach ($id in $modules.Keys) {
        $review = Invoke-SeatBuild "$build/review/SoulLink.ModuleRepository.dll" 'pack-executor' $id "$out/$id" "$out/$id.zip" $key
        $review | Set-Content -LiteralPath "$out/$id.review.json" -Encoding utf8NoBOM
    }
    $checks += "$out/game-automation.zip"
}
Invoke-SeatBuild @checks
Write-Output "离线验证完成，构建输出位于 $out。尚未进行仓库签名和发布。"
