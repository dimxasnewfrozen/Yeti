<#
.SYNOPSIS
    Fails if sample code references a backend library directly (AGENTS.md rule 2, D-012/D-013: Yeti is an SDK).

.DESCRIPTION
    Scans every samples/**/*.cs file (bin/ and obj/ excluded) for the namespaces of the libraries Yeti hides:
    Raylib_cs, Friflo, Box2D, Box3D, DotTiled, ImGuiNET, rlImGui_cs, BepuPhysics, BepuUtilities, LiteNetLib and DotRecast. A file fails if it
      1. has a using directive for one of them (plain, static, alias or global), or
      2. uses a qualified name that starts with one of them (Raylib_cs.Raylib.DrawText, global::Friflo.Engine.ECS.Entity).
    Comments are ignored. Samples may use only Yeti.*, System.Numerics and the BCL.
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

$forbidden = @('Raylib_cs', 'Friflo', 'Box2D', 'Box3D', 'DotTiled', 'ImGuiNET', 'rlImGui_cs', 'BepuPhysics', 'BepuUtilities', 'LiteNetLib', 'DotRecast')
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
    Write-Host "SDK boundary check FAILED ($($failures.Count) reference(s) to backend libraries in samples):" -ForegroundColor Red
    foreach ($f in $failures) { Write-Host "  - $f" -ForegroundColor Red }
    Write-Host 'Samples may use only Yeti.*, System.Numerics and the BCL (AGENTS.md rule 2).' -ForegroundColor Red
    exit 1
}

Write-Host "SDK boundary check passed: $($files.Count) sample file(s) reference no backend library." -ForegroundColor Green
exit 0
