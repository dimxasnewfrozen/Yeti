<#
.SYNOPSIS
    Fails if a headless project depends on graphics (AGENTS.md rule 1: core stays headless).

.DESCRIPTION
    For each headless project, checks
      1. its resolved NuGet packages, transitive included (dotnet list package --include-transitive),
         for any forbidden graphics package, and
      2. its transitive project references (from obj/project.assets.json) for Yeti.Client, Yeti.Editor or a client
         backend (Yeti.Backend, Yeti.Backend.Raylib, Yeti.Backend.Sdl3, Yeti.Backend.Vulkan, and any later Yeti.Backend.*), and
      3. that it doesn't copy Valve's steam_api library (YetiSteamSdk) unless it opts in with
         YetiSteamServer=true. Yeti.Steam itself is headless and allowed; Valve's native library is not, by default.
    Exits 0 when every project is clean and 1 otherwise. Runs on Windows PowerShell 5.1 and PowerShell 7
    (Windows and Linux). The projects are restored first; in CI it runs after the build, so that is a no-op.

.EXAMPLE
    pwsh tools/check-headless.ps1
#>
[CmdletBinding()]
param(
    # Repo root; defaults to the parent of this script's folder.
    [string]$Root = ''
)

$ErrorActionPreference = 'Stop'
# Resolved here, not in the param default: Windows PowerShell 5.1 leaves $PSScriptRoot empty there.
if (-not $Root) { $Root = Split-Path -Parent $PSScriptRoot }

# Projects that must stay headless. Add new physics/net/*.Shared/*.Server projects here.
$headless = @(
    'src/Yeti.Core/Yeti.Core.csproj',
    'src/Yeti.Physics2D/Yeti.Physics2D.csproj',
    'src/Yeti.Physics3D/Yeti.Physics3D.csproj',
    'src/Yeti.Net/Yeti.Net.csproj',
    'src/Yeti.Tiled/Yeti.Tiled.csproj',
    'src/Yeti.Navigation/Yeti.Navigation.csproj',
    'src/Yeti.Navigation.Physics3D/Yeti.Navigation.Physics3D.csproj',
    'src/Yeti.AI/Yeti.AI.csproj',
    'src/Yeti.AI.Navigation/Yeti.AI.Navigation.csproj',
    'src/Yeti.Gameplay/Yeti.Gameplay.csproj',
    'src/Yeti.Gameplay.Physics2D/Yeti.Gameplay.Physics2D.csproj',
    'src/Yeti.Gameplay.Physics3D/Yeti.Gameplay.Physics3D.csproj',
    'src/Yeti.Gameplay.AI/Yeti.Gameplay.AI.csproj',
    'src/Yeti.Gameplay.Dialogue/Yeti.Gameplay.Dialogue.csproj',
    'src/Yeti.Dialogue/Yeti.Dialogue.csproj',
    'src/Yeti.Testing/Yeti.Testing.csproj',
    # Steam is optional and runs on servers (Valve's library is loaded only by SteamPlugin, at run time);
    # the build-time import packages must not pull in graphics either.
    'src/Yeti.Steam/Yeti.Steam.csproj',
    'src/Yeti.Import/Yeti.Import.csproj',
    'src/Yeti.Import.Fbx/Yeti.Import.Fbx.csproj',
    'samples/Bounce.Shared/Bounce.Shared.csproj',
    'samples/Bounce.Server/Bounce.Server.csproj',
    'samples/Platformer.Shared/Platformer.Shared.csproj',
    'samples/Platformer.Server/Platformer.Server.csproj',
    'samples/Sandbox3D.Shared/Sandbox3D.Shared.csproj',
    'samples/Sandbox3D.Server/Sandbox3D.Server.csproj',
    'samples/Forest/Forest.Shared/Forest.Shared.csproj',
    'samples/Forest/Forest.Server/Forest.Server.csproj'
)
$forbiddenPackages = @('Raylib-cs', 'ImGui.NET',
    # The SDL3 backend's window, GPU, shader-compiler and glTF libraries.
    'SDL3-CS', 'SDL3-CS.Windows', 'SDL3-CS.Linux', 'SDL3-CS.MacOS', 'Glslang.NET', 'Vortice.SpirvCross', 'Vortice.SPIRV', 'SharpGLTF.Core',
    # The native Vulkan backend's binding and allocator.
    'Vortice.Vulkan', 'Vortice.VulkanMemoryAllocator')
$forbiddenProjects = @('Yeti.Client', 'Yeti.Editor', 'Yeti.Backend')
# Every client backend package is graphics, whatever its name after Yeti.Backend.
$forbiddenProjectPrefix = 'Yeti.Backend.'

$failures = New-Object System.Collections.Generic.List[string]

foreach ($rel in $headless) {
    $proj = Join-Path $Root $rel
    if (-not (Test-Path $proj)) {
        $failures.Add("${rel}: project not found")
        continue
    }
    Write-Host "Checking $rel"

    & dotnet restore $proj --verbosity quiet | Out-Host
    if ($LASTEXITCODE -ne 0) {
        $failures.Add("${rel}: dotnet restore failed (exit $LASTEXITCODE)")
        continue
    }

    # 1. Packages, direct and transitive.
    $json = (& dotnet list $proj package --include-transitive --format json) -join "`n"
    if ($LASTEXITCODE -ne 0) {
        $failures.Add("${rel}: dotnet list package failed (exit $LASTEXITCODE)")
        continue
    }
    $report = $json | ConvertFrom-Json
    foreach ($p in $report.projects) {
        foreach ($fw in $p.frameworks) {
            $all = @()
            if ($fw.topLevelPackages) { $all += $fw.topLevelPackages | ForEach-Object { @{ Id = $_.id; Version = $_.resolvedVersion; Kind = 'direct' } } }
            if ($fw.transitivePackages) { $all += $fw.transitivePackages | ForEach-Object { @{ Id = $_.id; Version = $_.resolvedVersion; Kind = 'transitive' } } }
            foreach ($pkg in $all) {
                foreach ($bad in $forbiddenPackages) {
                    if ($pkg.Id -ieq $bad) {
                        $failures.Add("${rel} ($($fw.framework)): references graphics package $($pkg.Id) $($pkg.Version) ($($pkg.Kind), via $(Split-Path -Leaf $p.path))")
                    }
                }
            }
        }
    }

    # 3. Valve's steam_api: Yeti.Build copies it into a publish when YetiSteamSdk is set, which a server must opt into.
    $props = (& dotnet msbuild $proj -nologo -getProperty:YetiSteamSdk -getProperty:YetiSteamServer) -join "`n"
    if ($LASTEXITCODE -eq 0 -and $props.TrimStart().StartsWith('{')) {
        $values = ($props | ConvertFrom-Json).Properties
        if ($values.YetiSteamSdk -and $values.YetiSteamServer -ne 'true') {
            $failures.Add("${rel}: sets YetiSteamSdk, which copies Valve's steam_api into its publish, without YetiSteamServer=true")
        }
    }

    # 2. Project references, transitive: every project in the restore graph is a 'project' library.
    $assetsPath = Join-Path (Split-Path -Parent $proj) 'obj/project.assets.json'
    if (-not (Test-Path $assetsPath)) {
        $failures.Add("${rel}: $assetsPath not found after restore")
        continue
    }
    $assets = Get-Content -Raw $assetsPath | ConvertFrom-Json
    foreach ($lib in $assets.libraries.PSObject.Properties) {
        if ($lib.Value.type -ne 'project') { continue }
        $name = ($lib.Name -split '/')[0]
        $isBad = $name.StartsWith($forbiddenProjectPrefix, [StringComparison]::OrdinalIgnoreCase)
        foreach ($bad in $forbiddenProjects) { if ($name -ieq $bad) { $isBad = $true } }
        if ($isBad) {
            $failures.Add("${rel}: references project $name ($($lib.Value.path))")
        }
    }
}

if ($failures.Count -gt 0) {
    Write-Host ''
    Write-Host "Headless check FAILED ($($failures.Count) problem(s)):" -ForegroundColor Red
    foreach ($f in $failures) { Write-Host "  - $f" -ForegroundColor Red }
    exit 1
}

Write-Host ''
Write-Host "Headless check passed: $($headless.Count) project(s) have no graphics packages or client/editor/backend references." -ForegroundColor Green
exit 0
