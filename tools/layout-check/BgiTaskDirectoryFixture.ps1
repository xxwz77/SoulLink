param([Parameter(Mandatory)][string]$TestRoot)
$ErrorActionPreference='Stop'
$TestRoot=[IO.Path]::GetFullPath($TestRoot)
if ($TestRoot -notmatch '^[DE]:\\' -or !(Test-Path -LiteralPath $TestRoot -PathType Container) -or
    (Get-Item -LiteralPath $TestRoot).LinkType -or [IO.Path]::GetTempPath().TrimEnd('\\') -ne $TestRoot.TrimEnd('\\')){throw 'isolated D/E test directory required'}
$dir=Join-Path $TestRoot ('bgi-dir-test-'+[guid]::NewGuid().ToString('N'))
foreach($leaf in @('real\a','beta','gamma','other','log-share','user-share')){
 $null=[IO.Directory]::CreateDirectory("$dir\$leaf")
 [IO.File]::WriteAllText("$dir\$leaf\BetterGI.exe","inert")
 foreach($part in @('log','User\ScriptGroup')){
  if(($leaf -eq 'log-share' -and $part -eq 'log') -or ($leaf -eq 'user-share' -and $part -like 'User*')){continue}
  $null=[IO.Directory]::CreateDirectory("$dir\$leaf\$part")
 }
}
foreach($pair in @(@('direct','real\a'),@('parent','real'),@('log-share\log','real\a\log'),@('user-share\User','real\a\User'))){
 $p=New-Item -ItemType Junction -Path "$dir\$($pair[0])" -Target "$dir\$($pair[1])"
 if($p.Target -ne "$dir\$($pair[1])"){throw 'junction mismatch'}
}
$dir
