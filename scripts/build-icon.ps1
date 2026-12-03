$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$temporary = Join-Path $projectRoot 'test-output'
New-Item -ItemType Directory -Force -Path $temporary | Out-Null
$generator = Join-Path $temporary 'IconBuilder.exe'
& $compiler /nologo /target:exe ("/out:" + $generator) /reference:System.Drawing.dll (Join-Path $PSScriptRoot 'IconBuilder.cs')
if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать генератор иконки.' }
& $generator (Join-Path $projectRoot 'assets') (Join-Path $projectRoot 'android\res\drawable-nodpi\karina_launcher.png')
if ($LASTEXITCODE -ne 0) { throw 'Не удалось создать иконку.' }
Write-Host 'Иконка Karina: Windows и Android.'
