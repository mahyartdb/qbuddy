# WorkBuddy Manager - stop the local service (Windows / PowerShell)
# Project root is the parent folder (server/, web/out, .env); sibling scripts come from $scriptDir
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $scriptDir
& (Join-Path $scriptDir 'service-tools.ps1') stop

$upstreamStop = Join-Path $root 'upstream\stop-workbuddy2api.cmd'
if (Test-Path $upstreamStop) {
    & cmd.exe /c $upstreamStop
}
Write-Host "All WorkBuddy services stopped."
