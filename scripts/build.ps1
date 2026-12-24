<#
.SYNOPSIS
    Builds RelayDock in Release configuration and runs the Core test suite.
.DESCRIPTION
    Uses a local SDK at %LOCALAPPDATA%\RelayDockBuild\dotnet\dotnet.exe when present,
    otherwise 'dotnet' from PATH.
#>
[CmdletBinding()]
param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

function Find-Dotnet {
    $local = Join-Path $env:LOCALAPPDATA "RelayDockBuild\dotnet\dotnet.exe"
    if (Test-Path $local) { return $local }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw "The .NET 8 SDK wasn't found. Install it from https://dotnet.microsoft.com/download/dotnet/8.0"
}

$dotnet = Find-Dotnet
Write-Host "Using $dotnet" -ForegroundColor DarkGray

& $dotnet build (Join-Path $root "src\RelayDock\RelayDock.csproj") -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

& $dotnet run --project (Join-Path $root "tests\RelayDock.Tests\RelayDock.Tests.csproj") -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

Write-Host "Build and tests succeeded." -ForegroundColor Green
