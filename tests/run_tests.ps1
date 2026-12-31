# Offline regression tests for the feature recognizer. No Mastercam process needed.
# Usage: powershell -ExecutionPolicy Bypass -File D:\MastercamDev\McAutoPath\tests\run_tests.ps1
$ErrorActionPreference = 'Stop'

$root  = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$mcam  = 'D:\Program Files\Mastercam 2024'
$csc   = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$fw    = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$exe   = Join-Path $mcam '_recognizer_tests.exe'
$dll   = Join-Path $root 'bin\McAutoPath.dll'
$out   = Join-Path $root 'out\recognizer_tests.txt'

if (-not (Test-Path $dll)) { throw "Build first: bin\McAutoPath.dll not found" }
if (-not (Test-Path (Split-Path -Parent $out))) { New-Item -ItemType Directory -Path (Split-Path -Parent $out) | Out-Null }

# CLR loads dependencies from the exe directory; SDK dll already lives there
$dep = Join-Path $mcam 'McAutoPath.dll'
Copy-Item -LiteralPath $dll -Destination $dep -Force

& $csc /nologo /target:exe /platform:x64 /codepage:65001 ('/out:' + $exe) `
    ('/r:' + $dep) ('/r:' + (Join-Path $mcam 'NETHook3_0.dll')) `
    ('/r:' + (Join-Path $fw 'System.dll')) ('/r:' + (Join-Path $fw 'System.Core.dll')) `
    (Join-Path $root 'tests\RecognizerTests.cs')
if ($LASTEXITCODE -ne 0) { Remove-Item -LiteralPath $exe -Force -ErrorAction SilentlyContinue; Remove-Item -LiteralPath $dep -Force; throw 'compile failed' }

& $exe | Out-File -FilePath $out -Encoding utf8
$code = $LASTEXITCODE
Remove-Item -LiteralPath $exe -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $dep -Force -ErrorAction SilentlyContinue

Get-Content -LiteralPath $out -Encoding UTF8
Write-Host ('Result file: ' + $out)
if ($code -ne 0) { throw "regression tests failed ($code)" }
Write-Host 'ALL PASS'
