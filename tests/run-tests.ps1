param([switch]$NativeProbe)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $PSScriptRoot 'ClipBridge.Tests\ClipBridge.Tests.csproj'
$dotnetArgs = @('run', '--project', $project, '-c', 'Release')
if ($NativeProbe) {
    $dotnetArgs += @('--', '--native-probe')
    Write-Host 'Native probe temporarily replaces the real clipboard and restores prior plain text if present.'
    & dotnet @dotnetArgs
    exit $LASTEXITCODE
}

$helperProject = Join-Path $root 'windows\ClipBridge.Pairing\ClipBridge.Pairing.csproj'
$helperExe = Join-Path $root 'windows\ClipBridge.Pairing\bin\Release\net8.0-windows\ClipBridge.Pairing.exe'
Write-Host 'Building ClipBridge.Pairing helper...'
& dotnet build $helperProject -c Release --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$env:CLIPBRIDGE_PAIRING_EXE = $helperExe

& dotnet @dotnetArgs
$testExit = $LASTEXITCODE
if ($testExit -ne 0) { exit $testExit }

$pairScript = Join-Path $root 'packaging\Pair-Phone.ps1'
Write-Host 'Running Pair-Phone script self-test...'
& powershell -NoProfile -ExecutionPolicy Bypass -File $pairScript -SelfTest
$scriptExit = $LASTEXITCODE
if ($scriptExit -ne 0) { exit $scriptExit }
exit 0