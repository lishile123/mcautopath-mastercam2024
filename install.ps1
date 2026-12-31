# Install-only helper: run this after closing Mastercam (which locks chooks\McAutoPath.dll).
# Usage: powershell -ExecutionPolicy Bypass -File D:\MastercamDev\McAutoPath\install.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$mcam = 'D:\Program Files\Mastercam 2024'
$dll  = Join-Path $root 'bin\McAutoPath.dll'
$chooks = Join-Path $mcam 'chooks'

if (-not (Test-Path $dll)) { throw "Build first: $dll not found" }
Copy-Item -LiteralPath $dll -Destination (Join-Path $chooks 'McAutoPath.dll') -Force
# Repo keeps .ft as UTF-8 text; Mastercam on Chinese Windows needs GBK/ANSI
$ft = Join-Path $root 'McAutoPath.ft'
if (Test-Path $ft) {
  $ftText = [System.IO.File]::ReadAllText($ft, [System.Text.Encoding]::UTF8)
  [System.IO.File]::WriteAllText((Join-Path $chooks 'McAutoPath.ft'), $ftText, [System.Text.Encoding]::GetEncoding(936))
}
Write-Host ('Installed: ' + (Join-Path $chooks 'McAutoPath.dll'))
Get-Item (Join-Path $chooks 'McAutoPath.dll') | Select-Object Length, LastWriteTime
