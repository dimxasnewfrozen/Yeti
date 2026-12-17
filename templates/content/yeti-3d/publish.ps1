<#
.SYNOPSIS
    Publishes YetiGame: a ready-to-ship client per OS and the headless server, in dist/ (Windows PowerShell 5.1 or
    PowerShell 7; needs the .NET 10 SDK).

.DESCRIPTION
    A thin wrapper over the YetiPublish MSBuild target (Yeti.Build), which does the work the same way on every OS and
    in the Yeti editor (Game > Publish...). Output:
      dist/YetiGame-<version>-<rid>/          the client, self-contained (no .NET install needed)
      dist/YetiGame.Server-<version>-<rid>/   the server (a Linux one has a Dockerfile)

    --rid <rid>          a RID to publish (repeat it, or a,b). Default: win-x64 and linux-x64. Also: osx-arm64
    --version <v>        the version (default: the project's Version)
    --pack-assets        pack assets/ into assets.yetipak next to the executable
    --no-server          skip the server            --no-client   skip the client
    --zip                also zip each folder       --docker      also build the server's Docker image (if Docker runs)
    --output <dir>       instead of dist/           -c <config>   instead of Release
    -p:Name=value        any other MSBuild property (see docs/PUBLISHING.md)

.EXAMPLE
    ./publish.ps1
.EXAMPLE
    ./publish.ps1 --rid win-x64 --version 1.0.0 --pack-assets --zip
#>
$ErrorActionPreference = 'Stop'
$argv = $args
$here = $PSScriptRoot
$project = Join-Path $here 'YetiGame.Client/YetiGame.Client.csproj'
$server = Join-Path $here 'YetiGame.Server/YetiGame.Server.csproj'

$rids = @()
$props = @()
for ($i = 0; $i -lt $argv.Count; $i++) {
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
            else { Write-Error "Unknown argument '$a' (see ./publish.ps1 --help)"; exit 2 }
        }
    }
}
if ($rids.Count -gt 0) { $props += "-p:YetiRids=$($rids -join ' ')" }

& dotnet msbuild $project -restore -t:YetiPublish -nologo -tl:off -nodeReuse:false -v:minimal "-p:YetiServerProject=$server" @props
exit $LASTEXITCODE
