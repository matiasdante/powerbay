<#
.SYNOPSIS  Imprime la sección de CHANGELOG.md de una versión (para las notas del release).
.EXAMPLE   pwsh tools/changelog-section.ps1 -Version 0.3.0
#>
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$File
)
if (-not $File) { $File = Join-Path $PSScriptRoot '..\CHANGELOG.md' }
$Version = $Version.TrimStart('v')
$lines = Get-Content -LiteralPath $File -Encoding utf8
$start = -1
for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match "^## \[$([regex]::Escape($Version))\]") { $start = $i + 1; break }
}
if ($start -lt 0) { Write-Error "CHANGELOG.md no tiene una sección '## [$Version]'."; exit 1 }
$end = $lines.Count
for ($i = $start; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match '^## \[' -or $lines[$i] -match '^\[[^\]]+\]: ') { $end = $i; break }
}
$text = ($lines[$start..($end - 1)] -join "`n").Trim()
if (-not $text) { Write-Error "La sección [$Version] de CHANGELOG.md está vacía."; exit 1 }
$text
