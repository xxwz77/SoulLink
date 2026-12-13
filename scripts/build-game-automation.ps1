#requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $BgiRoot,
    [Parameter(Mandatory)][string] $SoulLinkHostAssembly,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $AuthorKey,
    [string] $ReviewedPotRoutes
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$hostDll = (Resolve-Path -LiteralPath $SoulLinkHostAssembly).Path
$source = (Resolve-Path -LiteralPath $BgiRoot).Path
if ([Reflection.AssemblyName]::GetAssemblyName($hostDll).Version -lt [version]'7.2.3') {
    throw '需要 SoulLink 7.2.3 或更高版本的宿主程序集。'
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
$coop = Join-Path $out 'coop-dogfood'
$worker = Join-Path $stage 'worker'
$common = @('-c', 'Release', '--artifacts-path', $build, '-v:q')
function Invoke-SeatBuild {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "构建或离线验证失败，退出码 $LASTEXITCODE。" }
}

Invoke-SeatBuild build "$root/tools/coop-seat-pack" @common -o "$build/assets"
$assetArgs = @("$build/assets/SeatAssets.dll", $source, $worker)
if ($ReviewedPotRoutes) { $assetArgs += (Resolve-Path -LiteralPath $ReviewedPotRoutes).Path }
Invoke-SeatBuild @assetArgs
Invoke-SeatBuild publish "$root/tools/coop-seat-worker" @common -o $worker
Invoke-SeatBuild "$worker/SoulLink.Worker.dll" --verify
Invoke-SeatBuild build "$root/Plugins/GameAutomation" @common "-p:SoulLinkHostAssembly=$hostDll" -o "$build/game"
Invoke-SeatBuild build "$root/Plugins/CoopDogfood" @common "-p:SoulLinkHostAssembly=$hostDll" -o "$build/coop"
New-Item -ItemType Directory -Path $coop | Out-Null
Copy-Item -LiteralPath "$build/game/SoulLink.GameAutomation.Plugin.dll" -Destination "$stage/plugin.dll"
Copy-Item -LiteralPath "$build/coop/SoulLink.CoopDogfood.Plugin.dll" -Destination "$coop/plugin.dll"
$checks = @("$build/check/SeatCheck.dll", "$worker/SoulLink.Worker.exe", "$build/coop/SoulLink.CoopDogfood.Plugin.dll")
Invoke-SeatBuild build "$root/tools/coop-seat-check" @common "-p:SoulLinkHostAssembly=$hostDll" -o "$build/check"
if ($AuthorKey) {
    Invoke-SeatBuild build "$root/tools/module-repository" @common -o "$build/review"
    foreach ($id in 'game-automation','coop-dogfood') {
        $review = Invoke-SeatBuild "$build/review/SoulLink.ModuleRepository.dll" "pack-$id" "$out/$id" "$out/$id.zip" $key
        $review | Set-Content -LiteralPath "$out/$id.review.json" -Encoding utf8NoBOM
    }
    $checks += "$out/game-automation.zip"
}
Invoke-SeatBuild @checks
Write-Output "离线验证完成，构建输出位于 $out。尚未进行仓库签名和发布。"
