# Build and install McAutoPath.dll for Mastercam 2024 (NET-Hook 3.0)
# Usage: powershell -ExecutionPolicy Bypass -File D:\MastercamDev\McAutoPath\build.ps1
$ErrorActionPreference = 'Stop'

$mcam = 'D:\Program Files\Mastercam 2024'
$sdk  = Join-Path $mcam 'NETHook3_0.dll'
$csc  = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$fw   = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$bin  = Join-Path $here 'bin'
$dll  = Join-Path $bin 'McAutoPath.dll'
$chooks = Join-Path $mcam 'chooks'

if (-not (Test-Path $sdk)) { throw "SDK not found: $sdk" }
if (-not (Test-Path $csc)) { throw "csc.exe not found: $csc" }
if (-not (Test-Path $bin)) { New-Item -ItemType Directory -Path $bin | Out-Null }

$src = @(
  (Join-Path $here 'src\Models.cs'),
  (Join-Path $here 'src\GeometryModel.cs'),
  (Join-Path $here 'src\FeatureRecognizer.cs'),
  (Join-Path $here 'src\FeatureScanner.cs'),
  (Join-Path $here 'src\RuleEngine.cs'),
  (Join-Path $here 'src\PlanGenerator.cs'),
  (Join-Path $here 'src\McAutoPathHook.cs')
)

$args = @(
  '/target:library',
  '/platform:x64',
  '/optimize+',
  '/nologo',
  '/codepage:65001',
  ('/out:' + $dll),
  ('/r:' + $sdk),
  ('/r:' + (Join-Path $fw 'System.dll')),
  ('/r:' + (Join-Path $fw 'System.Core.dll')),
  ('/r:' + (Join-Path $fw 'System.Data.dll')),
  ('/r:' + (Join-Path $fw 'System.Drawing.dll')),
  ('/r:' + (Join-Path $fw 'System.Windows.Forms.dll'))
) + $src

Write-Host 'Compiling...'
& $csc $args
if ($LASTEXITCODE -ne 0) { throw "Compile failed, exit code $LASTEXITCODE" }

# Mastercam 运行时会锁定 chooks 下已加载的 DLL，安装失败不应让"编译"整体失败
$installed = $false
try {
  Copy-Item -LiteralPath $dll -Destination (Join-Path $chooks 'McAutoPath.dll') -Force
  $installed = $true
} catch {
  Write-Host ('Install deferred: ' + $_.Exception.Message)
  Write-Host 'Mastercam is running and has the old DLL loaded. Close Mastercam, then re-run this script (or run -InstallOnly).'
}
# Repo keeps .ft as UTF-8 text; Mastercam on Chinese Windows needs GBK/ANSI
$ft = Join-Path $here 'McAutoPath.ft'
if (Test-Path $ft) {
  try {
    $ftText = [System.IO.File]::ReadAllText($ft, [System.Text.Encoding]::UTF8)
    [System.IO.File]::WriteAllText((Join-Path $chooks 'McAutoPath.ft'), $ftText, [System.Text.Encoding]::GetEncoding(936))
  } catch { Write-Host ('FT install deferred: ' + $_.Exception.Message) }
}

Write-Host ('Built : ' + $dll)
if ($installed) { Write-Host ('Installed : ' + (Join-Path $chooks 'McAutoPath.dll')) }
Write-Host 'In Mastercam: Alt+C -> McAutoPath.dll, or add the ribbon command (Run).'
