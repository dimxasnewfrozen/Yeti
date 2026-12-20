<#
.SYNOPSIS
    Builds yeti_fbx.dll (ufbx + Yeti's flat wrapper) for win-x64 with MSVC.

.DESCRIPTION
    Finds Visual Studio's C compiler with vswhere, loads vcvars64, and compiles ufbx.c and yeti_fbx.c into
    src/Yeti.Import.Fbx/runtimes/win-x64/native/yeti_fbx.dll (or -OutDir). The static CRT (/MT) means the DLL needs no
    Visual C++ redistributable; /Brepro makes the output reproducible for the same compiler version. Prints the DLL's
    SHA-256. Runs on Windows PowerShell 5.1 and PowerShell 7, locally and in CI (.github/workflows/build-natives.yml).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File native/ufbx/build.ps1
#>
[CmdletBinding()]
param(
    [string]$OutDir = ''
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$root = Split-Path (Split-Path $here -Parent) -Parent
if (-not $OutDir) { $OutDir = Join-Path $root 'src/Yeti.Import.Fbx/runtimes/win-x64/native' }
New-Item -ItemType Directory -Force $OutDir | Out-Null

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (-not (Test-Path $vswhere)) { throw "vswhere.exe not found: install Visual Studio (or Build Tools) with the C++ workload." }
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'No Visual Studio installation with the C++ x64 tools (Microsoft.VisualStudio.Component.VC.Tools.x86.x64).' }
$vcvars = Join-Path $vs 'VC/Auxiliary/Build/vcvars64.bat'
if (-not (Test-Path $vcvars)) { throw "vcvars64.bat not found under $vs" }

$obj = Join-Path ([IO.Path]::GetTempPath()) ('yeti-fbx-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $obj | Out-Null
try {
    $dll = Join-Path $OutDir 'yeti_fbx.dll'
    # /W3 for ufbx (third-party, warning-clean at its defaults); /DUFBX_NO_ASSERT keeps release asserts out.
    $flags = '/nologo /O2 /MT /W3 /utf-8 /Brepro /DNDEBUG /DUFBX_NO_ASSERT /LD'
    $cmd = "`"$vcvars`" >nul && cl $flags /Fo`"$obj\\`" /Fe`"$dll`" `"$here\ufbx.c`" `"$here\yeti_fbx.c`" /link /Brepro /NOEXP /NOIMPLIB /INCREMENTAL:NO"
    & cmd.exe /c $cmd
    if ($LASTEXITCODE -ne 0) { throw "cl failed (exit $LASTEXITCODE)" }
    Get-ChildItem $OutDir -Filter 'yeti_fbx.*' | Where-Object { $_.Extension -ne '.dll' } | Remove-Item -Force
    $hash = (Get-FileHash $dll -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "built $dll"
    Write-Host "sha256 $hash"
}
finally {
    Remove-Item -Recurse -Force $obj -ErrorAction SilentlyContinue
}
