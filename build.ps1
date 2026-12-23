param([switch]$SkipTests)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $SkipTests) {
    & (Join-Path $root 'tests\run-tests.ps1')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$dist = Join-Path $root 'dist'
& dotnet publish (Join-Path $root 'windows\ClipBridge\ClipBridge.csproj') -c Release --no-restore -p:DebugType=None -p:DebugSymbols=false -o $dist --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

& dotnet publish (Join-Path $root 'windows\ClipBridge.Pairing\ClipBridge.Pairing.csproj') -c Release --no-restore -p:DebugType=None -p:DebugSymbols=false -o $dist --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$packaging = Join-Path $root 'packaging'
if (Test-Path $packaging) {
    Get-ChildItem -LiteralPath $packaging -File | Where-Object { $_.Extension -eq '.cmd' -or $_.Extension -eq '.ps1' } | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $dist -Force
    }
}
$required = @('ClipBridge.exe', 'Start-ClipBridge.cmd', 'Open-ClipBridge-Settings.cmd', 'ClipBridge.Pairing.exe', 'Pair-Phone.cmd', 'Pair-Phone.ps1')
foreach ($name in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $dist $name))) {
        Write-Error "Missing expected dist artifact: $name"
        exit 1
    }
}
Write-Host "Published to $dist"
$zip = Join-Path $root 'ClipBridge-win-x64.zip'
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -Path (Join-Path $dist '*') -DestinationPath $zip -CompressionLevel Optimal
Write-Host "Packaged $zip"
Write-Host 'Prerequisite on target PC: .NET 8 Desktop Runtime or newer (x64).'