# Builds the copier core + simulated broker + tests and runs them.
# Usage: run-tests.ps1 [-Filter <substring of Class.Method>] [-Core <dir>]
param([string]$Filter = '', [string]$Core = '')
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not $Core) { $Core = Join-Path $root 'core' }
$src = @()
$src += Get-ChildItem (Join-Path $Core '*.cs') | ForEach-Object { $_.FullName }
$src += Get-ChildItem (Join-Path $root 'sim\*.cs') | ForEach-Object { $_.FullName }
$src += Get-ChildItem (Join-Path $root 'tests\*.cs') | ForEach-Object { $_.FullName }
$exe = Join-Path $env:TEMP ("copier-tests-" + [guid]::NewGuid().ToString('N').Substring(0,8) + ".exe")
& (Join-Path $root 'build.ps1') -Out $exe -Src $src
if ($LASTEXITCODE -ne 0) { Write-Host "BUILD FAILED"; exit 1 }
try {
  if ($Filter) { & $exe $Filter } else { & $exe }
  $code = $LASTEXITCODE
} finally { Remove-Item -ErrorAction SilentlyContinue $exe }
exit $code
