<#
.SYNOPSIS
    Publishes a sample (Platformer, Sandbox3D or Bounce): a ready-to-ship client per OS and the headless server, in
    <repo>/dist/ (Windows PowerShell 5.1 or PowerShell 7; needs the .NET 10 SDK). Same flags as a template's publish.ps1.

.DESCRIPTION
    A thin wrapper over the YetiPublish MSBuild target (Yeti.Build), which does the work the same way on every OS and
    in the Yeti editor (Game > Publish...). Output:
      dist/<Sample>-<version>-<rid>/          the client, self-contained (no .NET install needed)
      dist/<Sample>.Server-<version>-<rid>/   the server (a Linux one has a Dockerfile)

    --rid <rid>          a RID to publish (repeat it, or a,b). Default: win-x64 and linux-x64. Also: osx-arm64
    --version <v>        the version (default: the project's Version)
    --pack-assets        pack assets/ into assets.yetipak next to the executable
    --no-server          skip the server            --no-client   skip the client
    --zip                also zip each folder       --docker      also build the server's Docker image (if Docker runs)
    --output <dir>       instead of dist/           -c <config>   instead of Release
    -p:Name=value        any other MSBuild property (see docs/PUBLISHING.md)

.EXAMPLE
    samples/publish.ps1 Platformer --rid win-x64 --pack-assets
.EXAMPLE
    samples/publish.ps1 Bounce --no-client --rid linux-x64 --docker
#>
$ErrorActionPreference = 'Stop'
$argv = $args
$here = $PSScriptRoot
if ($argv.Count -lt 1 -or ([string]$argv[0]).StartsWith('-')) {
    Write-Error 'Usage: samples/publish.ps1 <Platformer|Sandbox3D|Bounce> [flags] (see --help)'
    exit 2
}
$sample = [string]$argv[0]
$project = Join-Path $here "$sample.Client/$sample.Client.csproj"
if (-not (Test-Path $project)) { Write-Error "No sample client at $project"; exit 2 }

$rids = @()
$props = @()
for ($i = 1; $i -lt $argv.Count; $i++) {
    $a = [string]$argv[$i]
    $next = { if ($i + 1 -ge $argv.Count) { throw "$a needs a value" }; [string]$argv[$i + 1] }
    switch -CaseSensitive ($a) {
        '--rid'         { $rids += ((& $next) -split ','); $i++ }
        '--version'     { $props += "-p:YetiAppVersion=$(& $next)"; $i++ }
        '--pack-assets' { $props += '-p:YetiAssetPack=zip' }
        '--no-server'   { $props += '-p:YetiPublishServer=false' }
        '--no-client'   { $props += '-p:YetiPublishClient=false' }
        '--zip'         { $props += '-p:YetiZip=true' }
        '--docker'      { $props += '-p:YetiDocker=true' }
        '--output'      { $props += "-p:YetiDistDir=$($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath((& $next)))"; $i++ }
        '-c'            { $props += "-p:YetiConfiguration=$(& $next)"; $i++ }
        { $_ -in '-h', '--help' } { Get-Help $PSCommandPath -Detailed; exit 0 }
        default {
            if ($a.StartsWith('-p:')) { $props += $a }
            else { Write-Error "Unknown argument '$a' (see samples/publish.ps1 --help)"; exit 2 }
        }
    }
}
if ($rids.Count -gt 0) { $props += "-p:YetiRids=$($rids -join ' ')" }

& dotnet msbuild $project -restore -t:YetiPublish -nologo -tl:off -nodeReuse:false -v:minimal @props
exit $LASTEXITCODE
