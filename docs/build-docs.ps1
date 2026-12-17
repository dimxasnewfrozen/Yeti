<#
.SYNOPSIS
    Builds the docs site (DocFX, D-048) into artifacts/docs. Windows PowerShell 5.1 or PowerShell 7; needs the .NET 10
    runtime. Extra arguments go to docfx (for example --serve).

.DESCRIPTION
    `dotnet docfx` picks the newest build in the tool package (net11.0 in docfx 2.82.0), which fails on a machine whose
    newest .NET is a preview or release candidate. This script restores the pinned tool (.config/dotnet-tools.json)
    and runs its net10.0 build directly, the same on every machine and in CI.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File docs/build-docs.ps1
.EXAMPLE
    pwsh docs/build-docs.ps1 --serve
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
try {
    & dotnet tool restore
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $version = (Get-Content (Join-Path $root '.config/dotnet-tools.json') -Raw | ConvertFrom-Json).tools.docfx.version
    $packages = ((& dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', '').Trim()
    $docfx = Join-Path $packages "docfx/$version/tools/net10.0/any/docfx.dll"
    if (-not (Test-Path $docfx)) { [Console]::Error.WriteLine("error: no net10.0 build of docfx $version at $docfx"); exit 2 }
    & dotnet $docfx (Join-Path $root 'docs/docfx.json') @args
    exit $LASTEXITCODE
}
finally { Pop-Location }
