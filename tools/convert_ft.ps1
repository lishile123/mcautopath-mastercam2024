# The repository stores McAutoPath.ft as readable UTF-8 text (GitHub connectors push text).
# Mastercam on Chinese Windows reads .ft with the local ANSI codepage (GBK/936),
# so convert before deploying. Run after cloning/downloading the repo.
# Usage: powershell -ExecutionPolicy Bypass -File tools\convert_ft.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$src  = Join-Path $root 'McAutoPath.ft'
$mcam = 'D:\Program Files\Mastercam 2024'
$dst  = Join-Path $mcam 'chooks\McAutoPath.ft'
if (-not (Test-Path $src)) { throw "FT source not found: $src" }
if (-not (Test-Path (Split-Path -Parent $dst))) { throw "Mastercam chooks folder not found" }
$text = [System.IO.File]::ReadAllText($src, [System.Text.Encoding]::UTF8)
[System.IO.File]::WriteAllText($dst, $text, [System.Text.Encoding]::GetEncoding(936))
$bytes = [System.IO.File]::ReadAllBytes($dst)
Write-Host ('Converted UTF-8 -> GBK: ' + $dst + ' (' + $bytes.Length + ' bytes)')
Write-Host ([System.Text.Encoding]::GetEncoding(936).GetString($bytes))
