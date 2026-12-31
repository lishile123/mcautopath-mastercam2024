# Push this local repo to GitHub once the remote repository exists.
# Usage: powershell -ExecutionPolicy Bypass -File D:\MastercamDev\McAutoPath\push_to_github.ps1 -Repo mcautopath-mastercam2024
param(
    [Parameter(Mandatory = $true)][string]$Repo,
    [string]$Owner = 'lishile123'
)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$url = "https://github.com/$Owner/$Repo.git"
& git -C $here remote remove origin 2>$null
& git -C $here remote add origin $url
& git -C $here branch -M main
& git -C $here push -u origin main
if ($LASTEXITCODE -ne 0) { throw "git push failed (exit $LASTEXITCODE)" }
Write-Host "Pushed to $url"
