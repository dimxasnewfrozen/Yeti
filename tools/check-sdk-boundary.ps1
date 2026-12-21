<#
.SYNOPSIS
    Fails if sample code references a backend library directly (AGENTS.md rule 2, D-012/D-013: Yeti is an SDK).

.DESCRIPTION
    Scans every samples/**/*.cs file (bin/ and obj/ excluded) for the namespaces of the libraries Yeti hides:
    Raylib_cs, Friflo, Box2D, Box3D, DotTiled, ImGuiNET, BepuPhysics, BepuUtilities, LiteNetLib, DotRecast, and the SDL3
    backend's SDL3, Glslang, Vortice and SharpGLTF, and Yeti.Import's BCnEncoder and CommunityToolkit. A file fails if it
      1. has a using directive for one of them (plain, static, alias or global), or
      2. uses a qualified name that starts with one of them (Raylib_cs.Raylib.DrawText, global::Friflo.Engine.ECS.Entity).
    Comments are ignored. Samples may use only Yeti.*, System.Numerics and the BCL.

    Also checks every project in the repo (src, samples, templates, tools and tests) for a Raylib-cs package reference:
    only the raylib backend (Yeti.Backend.Raylib) and its own parity tests (Yeti.Backend.Raylib.Tests) may have one
    (D-073, since the M19 cut-over S11). Yeti.Client and Yeti.Editor reach raylib only through the backend's interfaces,
    and the SDL3 backend reaches raylib's audio and decoders only through its Yeti.Backend.Raylib project reference.
    Likewise the SDL3 backend's libraries (SDL3-CS and its native packages, Glslang.NET, Vortice.SpirvCross,
    Vortice.SPIRV, SharpGLTF.Core) may be referenced only by Yeti.Backend.Sdl3 and Yeti.Backend.Sdl3.Tests (D-074); SharpGLTF.Core
    also by Yeti.Import.Tests, which reads converted GLB files with it. The native Vulkan backend's libraries
    (Vortice.Vulkan, Vortice.VulkanMemoryAllocator; D-077) may be referenced only by Yeti.Backend.Vulkan and by
    Yeti.Backend.Sdl3.Tests, which holds its tests (they share the serial SDL3 device collection). The Vortice namespace
    is already banned in samples (Vortice.Vulkan included). The build-time texture encoder (BCnEncoder.Net,
    CommunityToolkit.HighPerformance; D-075) may be referenced only by Yeti.Import and Yeti.Import.Tests.
    Exits 0 when clean and 1 otherwise. Runs on Windows PowerShell 5.1 and PowerShell 7 (Windows and Linux).

.EXAMPLE
    pwsh tools/check-sdk-boundary.ps1
#>
[CmdletBinding()]
param(
    # Repo root; defaults to the parent of this script's folder.
    [string]$Root = ''
)

$ErrorActionPreference = 'Stop'
# Resolved here, not in the param default: Windows PowerShell 5.1 leaves $PSScriptRoot empty there.
if (-not $Root) { $Root = Split-Path -Parent $PSScriptRoot }
$Root = (Resolve-Path $Root).Path.TrimEnd('\', '/')

$forbidden = @('Raylib_cs', 'Friflo', 'Box2D', 'Box3D', 'DotTiled', 'ImGuiNET', 'BepuPhysics', 'BepuUtilities', 'LiteNetLib', 'DotRecast',
    'SDL3', 'Glslang', 'Vortice', 'SharpGLTF', 'BCnEncoder', 'CommunityToolkit')
$ns = '(?:' + (($forbidden | ForEach-Object { [regex]::Escape($_) }) -join '|') + ')'

# using Raylib_cs;  using static Raylib_cs.Raylib;  using Rl = Raylib_cs.Color;  global using Friflo.Engine.ECS;
$usingPattern = [regex]('^\s*(?:global\s+)?using\s+(?:static\s+)?(?:\w+\s*=\s*)?(?:global::)?' + $ns + '\b')
# Raylib_cs.Raylib.DrawText(...), global::Friflo.Engine.ECS.Entity, typeof(Box2D.NET.B2Vec2)
$qualifiedPattern = [regex]('(?<![\w.])(?:global::)?' + $ns + '\s*\.')

$samples = Join-Path $Root 'samples'
if (-not (Test-Path $samples)) {
    Write-Host "SDK boundary check FAILED: $samples not found." -ForegroundColor Red
    exit 1
}

$sep = [regex]::Escape([IO.Path]::DirectorySeparatorChar)
$generated = [regex]("${sep}(?:bin|obj)${sep}")
$files = @(Get-ChildItem -Path $samples -Recurse -File -Filter '*.cs' | Where-Object { -not $generated.IsMatch($_.FullName) })

$failures = New-Object System.Collections.Generic.List[string]

# Backend package references: each package only in these projects (by file name), anywhere in the repo.
$raylibAllowed = @('Yeti.Backend.Raylib.csproj', 'Yeti.Backend.Raylib.Tests.csproj')
$sdl3Allowed = @('Yeti.Backend.Sdl3.csproj', 'Yeti.Backend.Sdl3.Tests.csproj')
$vulkanAllowed = @('Yeti.Backend.Vulkan.csproj', 'Yeti.Backend.Sdl3.Tests.csproj')
$packageRules = @(
    @{ Packages = @('Raylib-cs'); Allowed = $raylibAllowed; Why = 'only the raylib backend may (D-073)' },
    @{ Packages = @('SDL3-CS', 'SDL3-CS.Windows', 'SDL3-CS.Linux', 'SDL3-CS.MacOS', 'Glslang.NET', 'Vortice.SpirvCross', 'Vortice.SPIRV')
       Allowed = $sdl3Allowed; Why = 'only the SDL3 backend may (D-074)' },
    # M23 (D-077): the native Vulkan backend's binding and allocator.
    @{ Packages = @('Vortice.Vulkan', 'Vortice.VulkanMemoryAllocator'); Allowed = $vulkanAllowed; Why = 'only the native Vulkan backend may (D-077)' },
    @{ Packages = @('SharpGLTF.Core'); Allowed = $sdl3Allowed + @('Yeti.Import.Tests.csproj')
       Why = 'only the SDL3 backend (D-074) and the FBX converter tests may' },
    # M21 (D-075 A1): the texture encoder runs at build time only, inside Yeti.Import.
    @{ Packages = @('BCnEncoder.Net', 'CommunityToolkit.HighPerformance'); Allowed = @('Yeti.Import.csproj', 'Yeti.Import.Tests.csproj')
       Why = 'only Yeti.Import may (build time only, D-075)' }
)
$projects = @(Get-ChildItem -Path $Root -Recurse -File -Filter '*.csproj' | Where-Object { -not $generated.IsMatch($_.FullName) })
foreach ($proj in $projects) {
    $text = [IO.File]::ReadAllText($proj.FullName)
    $rel = $proj.FullName.Substring($Root.Length).TrimStart('\', '/')
    foreach ($rule in $packageRules) {
        if ($rule.Allowed -contains $proj.Name) { continue }
        foreach ($package in $rule.Packages) {
            $pattern = New-Object regex ('<PackageReference\s+Include\s*=\s*"' + [regex]::Escape($package) + '"'), 'IgnoreCase'
            if ($pattern.IsMatch($text)) { $failures.Add("${rel}: references $package; $($rule.Why)") }
        }
    }
}

foreach ($file in $files) {
    $rel = $file.FullName.Substring($Root.Length).TrimStart('\', '/')
    $inBlockComment = $false
    $lineNo = 0
    foreach ($line in [IO.File]::ReadAllLines($file.FullName)) {
        $lineNo++
        # Strip comments (block and line) so prose that mentions a library doesn't count.
        $code = $line
        if ($inBlockComment) {
            $end = $code.IndexOf('*/')
            if ($end -lt 0) { continue }
            $code = $code.Substring($end + 2)
            $inBlockComment = $false
        }
        while (($start = $code.IndexOf('/*')) -ge 0) {
            $end = $code.IndexOf('*/', $start + 2)
            if ($end -lt 0) { $code = $code.Substring(0, $start); $inBlockComment = $true; break }
            $code = $code.Substring(0, $start) + ' ' + $code.Substring($end + 2)
        }
        $lineComment = $code.IndexOf('//')
        if ($lineComment -ge 0) { $code = $code.Substring(0, $lineComment) }

        if ($usingPattern.IsMatch($code) -or $qualifiedPattern.IsMatch($code)) {
            $failures.Add("${rel}:${lineNo}: $($line.Trim())")
        }
    }
}

if ($failures.Count -gt 0) {
    Write-Host ''
    Write-Host "SDK boundary check FAILED ($($failures.Count) reference(s) to backend libraries):" -ForegroundColor Red
    foreach ($f in $failures) { Write-Host "  - $f" -ForegroundColor Red }
    Write-Host 'Samples may use only Yeti.*, System.Numerics and the BCL (AGENTS.md rule 2).' -ForegroundColor Red
    exit 1
}

Write-Host "SDK boundary check passed: $($files.Count) sample file(s) reference no backend library; raylib packages only in $($raylibAllowed -join ', '); SDL3 backend packages only in $($sdl3Allowed -join ', '); Vulkan backend packages only in $($vulkanAllowed -join ', ')." -ForegroundColor Green
exit 0
