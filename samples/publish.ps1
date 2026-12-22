<#
.SYNOPSIS
    Publishes a sample (Platformer, Sandbox3D, Bounce, Forest or Wildwood): a ready-to-ship client per OS and the headless server, in
    <repo>/dist/ (Windows PowerShell 5.1 or PowerShell 7; needs the .NET 10 SDK). Same flags as a template's publish.ps1.
    On Windows, run samples/publish.cmd: it runs this script even where the execution policy blocks scripts.

.DESCRIPTION
    A thin wrapper over the YetiPublish MSBuild target (Yeti.Build), which does the work the same way on every OS and
    in the Yeti editor (Game > Publish...). Output:
      dist/<Sample>-<version>-<rid>/          the client, self-contained (no .NET install needed)
      dist/<Sample>.Server-<version>-<rid>/   the server (a Linux one has a Dockerfile)

    --rid <rid>          a RID to publish (repeat it, or a,b). Default: win-x64 and linux-x64. Also: osx-arm64
    --version <v>        the version, with at least one dot (default: the project's Version)
    --pack-assets        pack assets/ into assets.yetipak next to the executable
    --no-server          skip the server            --no-client   skip the client
    --zip                also zip each folder       --docker      also build the server's Docker image (if Docker runs)
    --output <dir>       instead of dist/           -c <config>   instead of Release
    --prop Name=value    any other MSBuild property (see docs/PUBLISHING.md); -p:Name=value works too

.EXAMPLE
    samples\publish.cmd Platformer --rid win-x64 --pack-assets
.EXAMPLE
    samples\publish.cmd Bounce --no-client --rid linux-x64 --prop YetiServerPort=9000 --docker
#>
$ErrorActionPreference = 'Stop'
$argv = $args
$here = $PSScriptRoot

# Errors exit 2, with the message on stderr.
function Stop-Publish([string]$message) { [Console]::Error.WriteLine("error: $message (see samples/publish.ps1 --help)"); exit 2 }

# The value after a flag. PowerShell hands numbers over as numbers (1.10 becomes 1.1), so callers that need text
# check the type.
function Get-FlagValue([string]$flag) {
    if ($script:i + 1 -ge $argv.Count) { Stop-Publish "$flag needs a value" }
    $script:i++
    return $argv[$script:i]
}

if ($argv.Count -ge 1 -and ([string]$argv[0]) -in '-h', '--help') { Get-Help $PSCommandPath -Detailed; exit 0 }
if ($argv.Count -lt 1 -or ([string]$argv[0]).StartsWith('-')) { Stop-Publish 'usage: samples/publish.ps1 <Platformer|Sandbox3D|Bounce|Forest|Wildwood> [flags]' }
$sample = [string]$argv[0]
$project = Join-Path $here "$sample.Client/$sample.Client.csproj"
# A sample in a folder of its own (samples/Forest/Forest.Client/...), like a game made from a template.
if (-not (Test-Path $project)) { $project = Join-Path $here "$sample/$sample.Client/$sample.Client.csproj" }
if (-not (Test-Path $project)) { Stop-Publish "no sample client at $project" }

$rids = @()
$props = @()
for ($script:i = 1; $script:i -lt $argv.Count; $script:i++) {
    $a = [string]$argv[$script:i]
    switch -CaseSensitive ($a) {
        '--rid'         { $rids += ([string](Get-FlagValue $a) -split ',') }
        '--version' {
            $v = Get-FlagValue $a
            if ($v -isnot [string] -or -not $v.Contains('.')) {
                Stop-Publish "--version needs a version with at least one dot, such as 1.0.0 (got '$([string]$v)'). Quote it so PowerShell keeps it as text: --version '1.10'"
            }
            $props += "-p:YetiAppVersion=$v"
        }
        '--pack-assets' { $props += '-p:YetiAssetPack=zip' }
        '--no-server'   { $props += '-p:YetiPublishServer=false' }
        '--no-client'   { $props += '-p:YetiPublishClient=false' }
        '--zip'         { $props += '-p:YetiZip=true' }
        '--docker'      { $props += '-p:YetiDocker=true' }
        '--output'      { $props += "-p:YetiDistDir=$($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath([string](Get-FlagValue $a)))" }
        '-c'            { $props += "-p:YetiConfiguration=$([string](Get-FlagValue $a))" }
        # PowerShell splits -p:Name=value into '-p:' (or '-p' with -File) and 'Name=value': join them again.
        { $_ -in '-p', '-p:', '--prop' } { $props += "-p:$([string](Get-FlagValue $a))" }
        { $_ -in '-h', '--help' } { Get-Help $PSCommandPath -Detailed; exit 0 }
        default {
            if ($a.StartsWith('-p:')) { $props += $a }
            else { Stop-Publish "unknown argument '$a'" }
        }
    }
}
if ($rids.Count -gt 0) { $props += "-p:YetiRids=$($rids -join ' ')" }

& dotnet msbuild $project -restore -t:YetiPublish -nologo -tl:off -nodeReuse:false -v:minimal @props
exit $LASTEXITCODE
