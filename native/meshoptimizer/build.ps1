<#
.SYNOPSIS
    Builds yeti_meshopt.dll (meshoptimizer v1.3 + Yeti's flat wrapper) for win-x64 with MSVC.

.DESCRIPTION
    Finds Visual Studio's C++ compiler with vswhere, loads vcvars64, and compiles the vendored meshoptimizer sources and
    yeti_meshopt.cpp into src/Yeti.Import/runtimes/win-x64/native/yeti_meshopt.dll (or -OutDir). The static CRT (/MT)
    means the DLL needs no Visual C++ redistributable; /Brepro makes the output reproducible for the same compiler
    version. No exceptions or RTTI (meshoptimizer uses neither). Prints the DLL's SHA-256. Runs on Windows PowerShell 5.1
    and PowerShell 7, locally and in CI (.github/workflows/build-natives.yml). Import time only (D-077 A7).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File native/meshoptimizer/build.ps1
#>
[CmdletBinding()]
param(
    [string]$OutDir = ''
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$root = Split-Path (Split-Path $here -Parent) -Parent
if (-not $OutDir) { $OutDir = Join-Path $root 'src/Yeti.Import/runtimes/win-x64/native' }
New-Item -ItemType Directory -Force $OutDir | Out-Null

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (-not (Test-Path $vswhere)) { throw "vswhere.exe not found: install Visual Studio (or Build Tools) with the C++ workload." }
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'No Visual Studio installation with the C++ x64 tools (Microsoft.VisualStudio.Component.VC.Tools.x86.x64).' }
$vcvars = Join-Path $vs 'VC/Auxiliary/Build/vcvars64.bat'
if (-not (Test-Path $vcvars)) { throw "vcvars64.bat not found under $vs" }

$sources = @('allocator.cpp', 'clusterizer.cpp', 'meshletutils.cpp', 'vcacheoptimizer.cpp', 'yeti_meshopt.cpp') |
    ForEach-Object { "`"$(Join-Path $here $_)`"" }
$obj = Join-Path ([IO.Path]::GetTempPath()) ('yeti-meshopt-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $obj | Out-Null
try {
    $dll = Join-Path $OutDir 'yeti_meshopt.dll'
    # /GR- /EHs-c-: no RTTI or exceptions; /W3 for the third-party sources (warning-clean at their defaults).
    $flags = '/nologo /O2 /MT /W3 /GR- /EHs-c- /D_HAS_EXCEPTIONS=0 /utf-8 /Brepro /DNDEBUG /LD'
    $cmd = "`"$vcvars`" >nul && cl $flags /Fo`"$obj\\`" /Fe`"$dll`" $($sources -join ' ') /link /Brepro /NOEXP /NOIMPLIB /INCREMENTAL:NO"
    & cmd.exe /c $cmd
    if ($LASTEXITCODE -ne 0) { throw "cl failed (exit $LASTEXITCODE)" }
    Get-ChildItem $OutDir -Filter 'yeti_meshopt.*' | Where-Object { $_.Extension -ne '.dll' } | Remove-Item -Force
    $hash = (Get-FileHash $dll -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "built $dll"
    Write-Host "sha256 $hash"
}
finally {
    Remove-Item -Recurse -Force $obj -ErrorAction SilentlyContinue
}
