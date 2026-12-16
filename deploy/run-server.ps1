<#
.SYNOPSIS
    Builds and runs a Yeti dedicated server without Docker (Windows, or PowerShell 7 on Linux; needs the .NET 10 SDK).

.DESCRIPTION
    Publishes the server project to artifacts/servers/<Name>/ (Release) and runs it from there. Ctrl+C stops it
    cleanly. Open the server's UDP port (7777 by default) in your firewall.

.EXAMPLE
    deploy/run-server.ps1
.EXAMPLE
    deploy/run-server.ps1 samples/Platformer.Server
.EXAMPLE
    deploy/run-server.ps1 samples/Bounce.Server --ticks 600
#>
param(
    # The server project folder, relative to the repo root.
    [string]$Project = 'samples/Bounce.Server',
    # Arguments passed to the server.
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$ServerArgs = @()
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$name = Split-Path -Leaf $Project
$csproj = Join-Path $root (Join-Path $Project "$name.csproj")
$out = Join-Path $root (Join-Path 'artifacts/servers' $name)

if (-not (Test-Path $csproj)) {
    Write-Error "$csproj not found (pass the project folder relative to the repo root)"
    exit 1
}

Write-Host "Publishing $Project -> $out"
& dotnet publish $csproj -c Release -o $out --nologo -v quiet
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Starting $name"
& dotnet (Join-Path $out "$name.dll") @ServerArgs
exit $LASTEXITCODE
