# ============================================================
#  OpenAiChat release build script
#
#  Usage:
#    .\publish.ps1                 -> framework-dependent single-file exe (~1-2 MB, needs .NET 10 runtime)
#    .\publish.ps1 -SelfContained  -> fully self-contained exe (~70 MB, no .NET needed)
#    .\publish.ps1 -Zip            -> additionally pack output into a zip archive
#
#  Works with Windows PowerShell 5.1 and PowerShell 7+.
# ============================================================

param(
    [switch]$SelfContained,
    [switch]$Zip,
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$scriptDir = $PSScriptRoot
$project   = Join-Path $scriptDir "OpenAiChat.csproj"
$outDir    = Join-Path $scriptDir "publish"

$scFlag  = "false"
$scLabel = "framework-dependent"
$extraArgs = @()

if ($SelfContained) {
    $scFlag  = "true"
    $scLabel = "self-contained"
    # single-file compression is only allowed for self-contained publishes (NETSDK1176)
    $extraArgs = @("-p:EnableCompressionInSingleFile=true")
}

# Terminals opened inside VS Code inherit variables from the C# Dev Kit that
# inject its own MSBuild targets into every build. Newer Dev Kit versions ship
# those tasks compiled for .NET 10, which fails on older SDKs with
# "MSB4062 ... Could not load file or assembly 'System.Runtime, Version=10.0.0.0'".
# Drop such variables for this script's process only (the terminal is untouched).
Get-ChildItem env: |
    Where-Object { $_.Value -match 'ms-dotnettools\.csdevkit[^;]*[\\/]msbuild' } |
    ForEach-Object {
        Write-Host "==> Ignoring VS Code C# Dev Kit build hook: $($_.Name)" -ForegroundColor DarkGray
        Remove-Item "env:$($_.Name)"
    }

Write-Host "==> Cleaning previous output: $outDir" -ForegroundColor Cyan
if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }

Write-Host "==> Publishing ($Configuration, win-x64, $scLabel)" -ForegroundColor Cyan
& dotnet publish $project `
    -c $Configuration `
    -r win-x64 `
    --self-contained $scFlag `
    -p:PublishSingleFile=true `
    @extraArgs `
    -o $outDir
if ($LASTEXITCODE -ne 0) {
    Write-Host "Publish FAILED (exit code $LASTEXITCODE)" -ForegroundColor Red
    exit $LASTEXITCODE
}

$exe = Join-Path $outDir "OpenAiChat.exe"
if (-not (Test-Path $exe)) {
    Write-Host "Publish succeeded but OpenAiChat.exe was not found in $outDir" -ForegroundColor Red
    exit 1
}

$sizeMB = [math]::Round((Get-Item $exe).Length / 1MB, 1)
Write-Host ""
Write-Host "==> Release binary ready: $exe  ($sizeMB MB)" -ForegroundColor Green

if ($Zip) {
    $zipPath = Join-Path $scriptDir "OpenAiChat-win-x64.zip"
    Write-Host "==> Creating archive: $zipPath" -ForegroundColor Cyan
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path (Join-Path $outDir "*") -DestinationPath $zipPath
    $zipMB = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
    Write-Host "==> Archive ready: $zipPath  ($zipMB MB)" -ForegroundColor Green
}