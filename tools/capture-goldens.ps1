<#
.SYNOPSIS
    Captures the M19 golden screenshots (and optionally the bench numbers) from the sample clients.

.DESCRIPTION
    Builds the sample clients (Release, plus Forest in Debug for the editor frame), then runs each golden scene with
    --smoke-frames N, which fixes the frame time (YETI_DEBUG_FIXED_DELTA) so frame N is the same on every run, and the
    window at --window 1280x720. Each screenshot is saved as <Out>/<scene>.png. Compare two folders with
    tools/compare-shots (dotnet run --project tools/compare-shots -- <expected> <actual>).

    -Backend sdl3 runs every scene (and bench) on the SDL3 backend (--backend sdl3, M20). Compare an SDL3 capture with a
    raylib one on the same machine with compare-shots --tolerance (the cross-backend rule, docs/design/sdl3-backend.md
    7.2); raylib captures keep the exact rule. -Backend vulkan runs them on the native Vulkan backend (--backend vulkan,
    M23); compare it with its own approved set (yeti-goldens/m23a-vulkan) with --tolerance. The default stays raylib even
    though the engine's default backend is native Vulkan since M23b B0a: every capture passes --backend explicitly.

    Needs a desktop session with a display and a GPU (Windows). Goldens depend on the GPU and driver, so they are kept
    outside git (docs/design/backend-abstraction.md, Q6).
    Runs on Windows PowerShell 5.1 and PowerShell 7.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools/capture-goldens.ps1 -Out C:\Rushdown\Kenny\yeti-goldens\baseline
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools/capture-goldens.ps1 -Out ..\goldens\run -SkipBuild -Scenes forest-overview,bounce
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools/capture-goldens.ps1 -Out ..\goldens\bench -Bench -SkipScenes
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools/capture-goldens.ps1 -Out C:\Rushdown\Kenny\yeti-goldens\m20-sdl3 -Backend sdl3
#>
[CmdletBinding()]
param(
    # Folder the screenshots (and bench.txt) are written to; created if missing.
    [Parameter(Mandatory = $true)][string]$Out,
    # Only these scene names, comma-separated (default: all).
    [string[]]$Scenes = @(),
    # Don't build first.
    [switch]$SkipBuild,
    # Also run the two benches (Forest overview and Sandbox3D --forest, --smoke 6 --bench, real time) into bench.txt.
    [switch]$Bench,
    # Run only the benches.
    [switch]$SkipScenes,
    # The client backend every scene and bench runs on (the samples' --backend flag). Always passed explicitly, so a capture
    # never follows the engine's default (native Vulkan since M23b B0a): the golden sets stay per backend (raylib, sdl3,
    # vulkan), and without -Backend the script captures raylib, as it always has.
    [ValidateSet('raylib', 'sdl3', 'vulkan')][string]$Backend = 'raylib',
    # The window's MSAA samples (--msaa); -1 (default) leaves each sample's own setting (4x).
    [int]$Msaa = -1,
    # Seconds before a sample that hasn't exited is stopped.
    [int]$TimeoutSeconds = 120,
    # Repo root; defaults to the parent of this script's folder.
    [string]$Root = ''
)

$ErrorActionPreference = 'Stop'
# powershell -File passes "a,b" as one string: split it.
$Scenes = @($Scenes | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
if (-not $Root) { $Root = Split-Path -Parent $PSScriptRoot }
$Root = (Resolve-Path $Root).Path
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path

$projects = @{
    'Bounce'     = @{ Proj = 'samples/Bounce.Client/Bounce.Client.csproj'; Exe = 'samples/Bounce.Client/bin/{0}/net10.0/Bounce.Client.exe'; Shot = 'bounce-smoke.png' }
    'Platformer' = @{ Proj = 'samples/Platformer.Client/Platformer.Client.csproj'; Exe = 'samples/Platformer.Client/bin/{0}/net10.0/Platformer.Client.exe'; Shot = 'platformer-smoke.png' }
    'Sandbox3D'  = @{ Proj = 'samples/Sandbox3D.Client/Sandbox3D.Client.csproj'; Exe = 'samples/Sandbox3D.Client/bin/{0}/net10.0/Sandbox3D.Client.exe'; Shot = 'sandbox3d-smoke.png' }
    'Forest'     = @{ Proj = 'samples/Forest/Forest.Client/Forest.Client.csproj'; Exe = 'samples/Forest/Forest.Client/bin/{0}/net10.0/Forest.Client.exe'; Shot = 'forest-smoke.png' }
    'Wildwood'   = @{ Proj = 'samples/Wildwood/Wildwood.Client/Wildwood.Client.csproj'; Exe = 'samples/Wildwood/Wildwood.Client/bin/{0}/net10.0/Wildwood.Client.exe'; Shot = 'wildwood-{0}.png' } # saved under the --golden name
}
$forestServer = @{ Proj = 'samples/Forest/Forest.Server/Forest.Server.csproj'; Exe = 'samples/Forest/Forest.Server/bin/Release/net10.0/Forest.Server.exe' }
# Forest scenes load a navmesh baked ahead of time (written into the client's bin/<config>/net10.0/assets, not into git),
# so the enemies don't start moving on whichever frame a background bake happens to finish.
$forestNavMesh = @('--prebaked-navmesh')

# name, sample, configuration, frames, extra arguments
$golden = @(
    @('bounce', 'Bounce', 'Release', 120, @()),
    @('platformer-menu', 'Platformer', 'Release', 90, @()),
    @('sandbox3d-default', 'Sandbox3D', 'Release', 180, @()),
    @('sandbox3d-forest', 'Sandbox3D', 'Release', 240, @('--forest')),
    @('sandbox3d-vfx', 'Sandbox3D', 'Release', 180, @('--trails', '--decals')),
    @('sandbox3d-post', 'Sandbox3D', 'Release', 180, @('--sky', '--ssao')),
    @('sandbox3d-ui', 'Sandbox3D', 'Release', 180, @('--ui-demo')),
    @('sandbox3d-dialogue', 'Sandbox3D', 'Release', 300, @('--dialogue-demo')),
    @('forest-spawn', 'Forest', 'Release', 240, $forestNavMesh),
    @('forest-overview', 'Forest', 'Release', 240, (@('--view', 'overview') + $forestNavMesh)),
    @('forest-forest', 'Forest', 'Release', 240, (@('--view', 'forest') + $forestNavMesh)),
    @('forest-night', 'Forest', 'Release', 240, (@('--hour', '21') + $forestNavMesh)),
    @('forest-topdown', 'Forest', 'Release', 240, (@('--top-down') + $forestNavMesh)),
    @('forest-editor', 'Forest', 'Debug', 240, (@('--editor') + $forestNavMesh)),
    @('wildwood-path', 'Wildwood', 'Release', 240, @('--golden', 'path')),
    @('wildwood-clearing', 'Wildwood', 'Release', 240, @('--golden', 'clearing')),
    @('wildwood-night', 'Wildwood', 'Release', 240, @('--golden', 'night')),
    @('wildwood-rain', 'Wildwood', 'Release', 240, @('--golden', 'rain'))
)

function Invoke-Sample([string]$exe, [string[]]$arguments, [string]$workDir, [hashtable]$envVars) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    $psi.Arguments = ($arguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' '
    $psi.WorkingDirectory = $workDir
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    foreach ($k in $envVars.Keys) { $psi.EnvironmentVariables[$k] = $envVars[$k] }
    $p = [System.Diagnostics.Process]::Start($psi)
    $stdout = $p.StandardOutput.ReadToEndAsync()
    $stderr = $p.StandardError.ReadToEndAsync()
    if (-not $p.WaitForExit($TimeoutSeconds * 1000)) {
        $p.Kill()
        $p.WaitForExit()
        throw "$exe $($psi.Arguments) did not exit within $TimeoutSeconds s (stopped)."
    }
    return @{ Code = $p.ExitCode; Out = $stdout.Result + $stderr.Result }
}

$selected = @($golden | Where-Object { $Scenes.Count -eq 0 -or $Scenes -contains $_[0] })
if (-not $SkipBuild) {
    $builds = @{}
    foreach ($g in $selected) { $builds["$($g[1])|$($g[2])"] = $true }
    if ($Bench) { $builds['Forest|Release'] = $true; $builds['Sandbox3D|Release'] = $true }
    foreach ($key in $builds.Keys) {
        $sample, $config = $key -split '\|'
        Write-Host "Building $sample ($config)"
        & dotnet build (Join-Path $Root $projects[$sample].Proj) -c $config --verbosity quiet --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Build of $sample ($config) failed." }
    }
    if ($builds.Keys -match '^Forest\|') {
        Write-Host 'Building Forest.Server (Release)'
        & dotnet build (Join-Path $Root $forestServer.Proj) -c Release --verbosity quiet --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Build of Forest.Server failed.' }
    }
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('yeti-goldens-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $work | Out-Null
$failures = 0
try {
    $forestConfigs = @($selected | Where-Object { $_[1] -eq 'Forest' } | ForEach-Object { $_[2] } | Select-Object -Unique)
    if ($SkipScenes) { $forestConfigs = @() }
    foreach ($config in $forestConfigs) {
        $navMesh = Join-Path (Split-Path -Parent (Join-Path $Root ($projects['Forest'].Exe -f $config))) 'assets/forest.navmesh'
        if (Test-Path $navMesh) { continue }
        Write-Host "Baking $navMesh"
        $r = Invoke-Sample (Join-Path $Root $forestServer.Exe) @('--save-navmesh', $navMesh) $work @{}
        if ($r.Code -ne 0 -or -not (Test-Path $navMesh)) { Write-Host $r.Out; throw "Forest.Server --save-navmesh failed (exit $($r.Code))." }
    }
    if (-not $SkipScenes) {
        foreach ($g in $selected) {
            $name, $sample, $config, $frames, $extra = $g
            $info = $projects[$sample]
            $exe = Join-Path $Root ($info.Exe -f $config)
            $shot = Join-Path $work ($info.Shot -f ($name -replace '^wildwood-', ''))
            if (Test-Path $shot) { Remove-Item $shot }
            $arguments = @('--window', '1280x720', '--backend', $Backend, '--smoke-frames', "$frames") + $extra
            if ($Msaa -ge 0) { $arguments += @('--msaa', "$Msaa") }
            $r = Invoke-Sample $exe $arguments $work @{ 'YETI_DEBUG_FIXED_DELTA' = '0.016666666666666666' }
            if ($r.Code -ne 0 -or -not (Test-Path $shot)) {
                Write-Host "FAIL $name (exit $($r.Code))" -ForegroundColor Red
                Write-Host $r.Out
                $failures++
                continue
            }
            Move-Item -Force $shot (Join-Path $Out "$name.png")
            # M23 A6: a frame whose render graph didn't compile is drawn without it (and logged once): say so.
            $recorder = ($r.Out -split "`n") | Where-Object { $_ -match 'Frame recorder:' } | Select-Object -First 1
            if ($recorder) { Write-Host "warn $name`: $($recorder.Trim())" -ForegroundColor Yellow }
            Write-Host "ok   $name"
        }
    }
    if ($Bench) {
        $lines = New-Object System.Collections.Generic.List[string]
        $benches = @(
            @('forest-overview', 'Forest', @('--view', 'overview', '--smoke', '6', '--bench')),
            @('sandbox3d-forest', 'Sandbox3D', @('--forest', '--smoke', '6', '--bench'))
        )
        foreach ($b in $benches) {
            $name, $sample, $arguments = $b
            $exe = Join-Path $Root ($projects[$sample].Exe -f 'Release')
            $r = Invoke-Sample $exe (@('--window', '1280x720', '--backend', $Backend) + $arguments) $work @{}
            $hit = ($r.Out -split "`n") | Where-Object { $_ -match 'bench' } | Select-Object -Last 1
            if (-not $hit) { $hit = "(no bench line; exit $($r.Code))"; $failures++ }
            $lines.Add("${name}: $($hit.Trim())")
            Write-Host "bench $name`: $($hit.Trim())"
        }
        $lines | Set-Content -Encoding utf8 (Join-Path $Out 'bench.txt')
    }
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}

if ($failures -gt 0) {
    Write-Host "$failures capture(s) failed." -ForegroundColor Red
    exit 1
}
Write-Host "Captured into $Out ($Backend)" -ForegroundColor Green
exit 0
