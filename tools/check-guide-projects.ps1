# Builds every chapter project of the guides (samples/*/guide/chapter-*) against the engine source, and runs each one's server
# for a moment, which loads its scene. They aren't part of Yeti.slnx, so an engine change could break them unnoticed.
#
#     pwsh tools/check-guide-projects.ps1 [-Configuration Release] [-Ticks 120]
param([string]$Configuration = 'Release', [int]$Ticks = 120)
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
$chapters = @(Get-ChildItem -Path (Join-Path $root 'samples/*/guide/chapter-*') -Directory | Sort-Object FullName)
if ($chapters.Count -eq 0) { throw 'No chapter projects found.' }

$failed = @()
foreach ($chapter in $chapters) {
    $name = $chapter.FullName.Substring($root.Length + 1)
    Write-Host "== $name"
    $solution = Get-ChildItem -Path $chapter.FullName -Filter *.slnx | Select-Object -First 1
    & dotnet build $solution.FullName -c $Configuration -warnaserror -nologo -v quiet
    if ($LASTEXITCODE -ne 0) { $failed += "$name doesn't build"; continue }
    $server = Get-ChildItem -Path $chapter.FullName -Directory -Filter *.Server | Select-Object -First 1
    & dotnet run -c $Configuration --no-build --project $server.FullName -- --ticks $Ticks
    if ($LASTEXITCODE -ne 0) { $failed += "$name's server fails" }
}

if ($failed.Count -gt 0) {
    $failed | ForEach-Object { Write-Host "FAILED: $_" }
    exit 1
}
Write-Host "OK: $($chapters.Count) chapter projects build and load."
