<#
.SYNOPSIS
    Publishes RelayDock as a self-contained, single-file Windows x64 executable.
.DESCRIPTION
    Output defaults to <repo>\dist. The published RelayDock.exe bundles the .NET 8
    runtime and WPF, so the target PC does not need .NET installed.
#>
[CmdletBinding()]
param(
    [string]$Runtime = "win-x64",
    [string]$Output = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if (-not $Output) { $Output = Join-Path $root "dist" }

function Find-Dotnet {
    $local = Join-Path $env:LOCALAPPDATA "RelayDockBuild\dotnet\dotnet.exe"
    if (Test-Path $local) { return $local }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw "The .NET 8 SDK wasn't found. Install it from https://dotnet.microsoft.com/download/dotnet/8.0"
}

$dotnet = Find-Dotnet
Write-Host "Using $dotnet" -ForegroundColor DarkGray

& $dotnet publish (Join-Path $root "src\RelayDock\RelayDock.csproj") `
    -c Release -r $Runtime --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:DebugSymbols=false `
    -o $Output --nologo
if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

$exe = Join-Path $Output "RelayDock.exe"
if (-not (Test-Path $exe)) { throw "Publish finished but RelayDock.exe wasn't found in $Output" }

$size = [math]::Round((Get-Item $exe).Length / 1MB, 1)
Write-Host "Published $exe ($size MB)" -ForegroundColor Green
