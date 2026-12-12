param([string]$Version)

$ErrorActionPreference = 'Stop'
if (!$Version) { $Version = & (Join-Path $PSScriptRoot 'get-app-version.ps1') }
if ($Version -notmatch '\A\d+\.\d+\.\d+\z') { throw 'Укажите версию в формате 0.10.0.' }

$releaseFolder = Join-Path (Split-Path $PSScriptRoot) 'docs\releases'
$markdown = Get-Content -LiteralPath (Join-Path $releaseFolder "$Version.md") -Encoding utf8 -Raw
$translations = Get-Content -LiteralPath (Join-Path $releaseFolder "$Version-app.json") -Encoding utf8 -Raw | ConvertFrom-Json
$notes = [ordered]@{}
foreach ($language in @('en', 'ru')) {
    $translation = $translations.$language
    if ($translation -isnot [array] -or $translation.Count -eq 0) {
        throw "Добавьте пункты описания для языка '$language' в $Version-app.json."
    }
    foreach ($line in $translation) {
        if ($line -isnot [string] -or [string]::IsNullOrWhiteSpace($line)) {
            throw "В описании для языка '$language' должны быть непустые текстовые пункты."
        }
    }
    $notes[$language] = @($translation | Select-Object -First 3)
}
$json = ConvertTo-Json -InputObject $notes -Compress
$data = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json))
if ($json.Length -gt 8192 -or $data.Length -gt 16384) { throw 'Сократите пункты описания обновления.' }

$body = [regex]::Replace($markdown, '(?m)^<!-- karina-app-notes:v1 [^\r\n]* -->\r?\n?', '').TrimEnd()
$body + "`n`n<!-- karina-app-notes:v1 $data -->"
