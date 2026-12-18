<#
.SYNOPSIS
    Windows end to end of a generated game's publish.cmd (M14, the M13 priorities): Windows PowerShell 5.1 runs
    publish.ps1, with the -p: and --version cases. CI's `publish-windows` job; also runs locally:

        powershell -NoProfile -ExecutionPolicy Bypass -File .github/scripts/publish-windows.ps1 [work-dir]

    The game uses local engine source (--YetiSource), so no packages are needed. Fails on the first problem.
#>
param([string]$Work = (Join-Path $PSScriptRoot '..\..\artifacts\publish-windows'))
# Not 'Stop': Windows PowerShell 5.1 turns a native command's stderr into error records when output is redirected.
$ErrorActionPreference = 'Continue'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

function Step([string]$m) { Write-Host ''; Write-Host "==> $m" }
function Fail([string]$m) { Write-Host "::error::publish-windows: $m"; exit 1 }
function Invoke-Native([string]$exe, [string[]]$arguments) {
    & $exe @arguments | Out-Host
    return $LASTEXITCODE
}

Write-Host "PowerShell $($PSVersionTable.PSVersion) ($($PSVersionTable.PSEdition))"
if (Test-Path $Work) { Remove-Item -Recurse -Force $Work }
New-Item -ItemType Directory -Force $Work | Out-Null
$Work = (Resolve-Path $Work).Path
$game = Join-Path $Work 'WinGame'
$hive = Join-Path $Work 'template-hive'

Step 'Generate WinGame from the yeti-2d template (local engine source)'
if ((Invoke-Native dotnet @('new', 'install', (Join-Path $root 'templates\content'), '--force', '--debug:custom-hive', $hive)) -ne 0) { Fail 'dotnet new install failed' }
if ((Invoke-Native dotnet @('new', 'yeti-2d', '-n', 'WinGame', '-o', $game, '--YetiSource', (Join-Path $root 'src'), '--debug:custom-hive', $hive)) -ne 0) { Fail 'dotnet new failed' }
$publish = Join-Path $game 'publish.cmd'

Step 'publish.cmd --help'
if ((Invoke-Native $publish @('--help')) -ne 0) { Fail '--help should exit 0' }

Step "publish.cmd --version 2 is refused (a version needs a dot)"
$code = Invoke-Native $publish @('--version', '2', '--no-server')
if ($code -ne 2) { Fail "--version 2 should fail with exit code 2, got $code" }

Step 'publish.cmd --rid win-x64 --version 1.10 -p:YetiAssetPack=zip --prop YetiServerPort=9000'
# 1.10 must stay 1.10 (not the number 1.1), and -p:Name=value (which PowerShell splits in two) must arrive whole.
$code = Invoke-Native $publish @('--rid', 'win-x64', '--version', '1.10', '-p:YetiAssetPack=zip', '--prop', 'YetiServerPort=9000')
if ($code -ne 0) { Fail "publish failed with exit code $code" }
$client = Join-Path $game 'dist\WinGame-1.10-win-x64'
$server = Join-Path $game 'dist\WinGame.Server-1.10-win-x64'
if (-not (Test-Path (Join-Path $client 'WinGame.Client.exe'))) { Fail "no WinGame.Client.exe in $client" }
if (-not (Test-Path (Join-Path $client 'assets.yetipak'))) { Fail "-p:YetiAssetPack=zip didn't reach the publish: no assets.yetipak in $client" }
if (Test-Path (Join-Path $client 'assets')) { Fail "loose assets left next to the pack in $client" }
if (-not (Test-Path (Join-Path $server 'WinGame.Server.exe'))) { Fail "no WinGame.Server.exe in $server" }
$fileVersion = (Get-Item (Join-Path $client 'WinGame.Client.dll')).VersionInfo.ProductVersion
Write-Host "WinGame.Client.dll product version: $fileVersion"
if (-not $fileVersion.StartsWith('1.10')) { Fail "the client's version is $fileVersion, not 1.10" }

Step 'Run the published Windows server: --ticks 60'
$p = Start-Process -FilePath (Join-Path $server 'WinGame.Server.exe') -ArgumentList '--ticks', '60' -NoNewWindow -PassThru
$null = $p.Handle # Windows PowerShell only reports ExitCode for a process whose handle was opened
if (-not $p.WaitForExit(60000)) { $p.Kill(); Fail 'the server did not exit after 60 ticks' }
if ($p.ExitCode -ne 0) { Fail "the server exited with $($p.ExitCode)" }

Step 'Through PowerShell itself: ./publish.ps1 refuses an unquoted 1.10 (the number 1.1)'
$code = Invoke-Native powershell @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', "& '$game\publish.ps1' --version 1.10 --no-server; exit `$LASTEXITCODE")
if ($code -ne 2) { Fail "an unquoted 1.10 typed at a PowerShell prompt should be refused (exit 2), got $code" }

Write-Host ''
Write-Host 'publish-windows: PASS'
exit 0
