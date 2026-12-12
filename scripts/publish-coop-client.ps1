#requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$SigningKeyFile,
    [string]$ArtifactsDirectory
)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$output = [IO.Path]::GetFullPath($OutputDirectory)
$stage = [IO.Directory]::CreateTempSubdirectory('soullink-coop-client-')
$exeName = 'SoulLink.CoopClient.exe'
$version = '1.0.3'

try {
    $publishArgs = @('-c','Release','-r','win-x64','-f','net11.0-windows10.0.26100.0',
        '--self-contained','true','-p:CoopClient=true','-p:BuildReleaseTools=false','-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true','-p:IncludeAllContentForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true',
        '-p:DebugType=none','-o',$stage.FullName,'-v:q')
    if ($ArtifactsDirectory) { $publishArgs += @('--artifacts-path', [IO.Path]::GetFullPath($ArtifactsDirectory)) }
    dotnet publish (Join-Path $project 'SoulLink.csproj') @publishArgs
    if ($LASTEXITCODE -ne 0) { throw '独立客户端构建失败。' }
    [void][IO.Directory]::CreateDirectory($output)
    $exe = Join-Path $output $exeName
    Copy-Item -LiteralPath (Join-Path $stage.FullName 'SoulLink.exe') -Destination $exe
    Copy-Item -LiteralPath (Join-Path $project 'docs/COOP-CLIENT-README.md') -Destination (Join-Path $output 'SoulLink.CoopClient.README.md')
    if (!$SigningKeyFile) { Get-Item -LiteralPath $exe; return }

    $size = (Get-Item -LiteralPath $exe).Length
    $digest = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    $material = @('coop-client-v1', $exeName, $version, $size.ToString([Globalization.CultureInfo]::InvariantCulture), $digest) -join [char]10
    $key = [Security.Cryptography.ECDsa]::Create()
    try {
        $bytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $SigningKeyFile).Path)
        try {
            $read = 0
            $key.ImportPkcs8PrivateKey($bytes, [ref]$read)
            if ($read -ne $bytes.Length) { throw '签名密钥无效。' }
        } finally {
            [Security.Cryptography.CryptographicOperations]::ZeroMemory($bytes)
        }
        $source = Get-Content -LiteralPath (Join-Path $project 'Services/DesktopPlugins.cs') -Raw
        $public = [regex]::Match($source, 'private const string SigningKey = "([A-Za-z0-9+/=]+)";').Groups[1].Value
        if ([Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()) -cne $public) { throw '签名密钥当前未受模块仓库信任。' }
        $signature = $key.SignData([Text.Encoding]::UTF8.GetBytes($material), [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
        [ordered]@{ version = $version; size = $size; sha256 = $digest; signature = [Convert]::ToBase64String($signature) } |
            ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $output 'release.json') -Encoding utf8NoBOM
    } finally { $key.Dispose() }
    Get-Item -LiteralPath $exe, (Join-Path $output 'release.json')
} finally {
    $temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($stage.Name.StartsWith('soullink-coop-client-', [StringComparison]::Ordinal) -and $stage.Parent.FullName -eq $temp) {
        [IO.Directory]::Delete($stage.FullName, $true)
    }
}
