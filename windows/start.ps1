# WorkBuddy Manager - local start script (Windows / PowerShell)
$ErrorActionPreference = 'Stop'
# Project root (server/, web/out, .env, upstream/) is the parent of windows\. Use $root for in-project
# paths; $scriptDir only for sibling scripts in this folder.
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $scriptDir
Set-Location $root

# 1. Prepare the environment (.env, upstream config, folders, Python env, frontend build).
#    Idempotent; shared with the desktop launcher.
& (Join-Path $scriptDir 'prepare.ps1')

# 2. Resolve the Python interpreter (bundled runtime first, uv venv as fallback)
. (Join-Path $scriptDir 'python-env.ps1')
$python = Get-WbPython -Root $root
if (-not $python) {
    Write-Error "No usable Python environment found (.runtime\python or .venv). Run windows\prepare.ps1 first."
    exit 1
}

# 3. Encoding settings and argument parsing
$env:PYTHONUTF8 = '1'
$env:PYTHONIOENCODING = 'utf-8'

$bindHost = '127.0.0.1'
$bindPort = '7864'
$envPath = Join-Path $root '.env'
if (Test-Path $envPath) {
    foreach ($line in Get-Content $envPath) {
        if ($line -match '^\s*WB_MANAGER_HOST\s*=\s*(\S+)') { $bindHost = $Matches[1] }
        elseif ($line -match '^\s*WB_MANAGER_PORT\s*=\s*(\S+)') { $bindPort = $Matches[1] }
    }
}

# Bind address -> connectable address: wildcards (0.0.0.0 / ::) and localhost become 127.0.0.1,
# bare IPv6 gets brackets. :: maps to 127.0.0.1 too -- server/serve.py binds it dual-stack, so
# IPv4 loopback always works. Scripts do not dot-source each other, so this duplicates EnvConfig.ToConnectHost (C#).
function Get-WbConnectHost($addr) {
    $h = "$addr".Trim()
    if (-not $h) { return '127.0.0.1' }
    if ($h -match '^\[(.*)\]$') { $h = $Matches[1] }
    if ($h -eq '0.0.0.0' -or $h -eq '*' -or $h -eq '::' -or $h -eq '::0') { return '127.0.0.1' }
    if ($h -ieq 'localhost') { return '127.0.0.1' }
    if ($h -match ':') { return "[$h]" }
    return $h
}

# 4. Start the upstream service alongside
$upstreamScript = Join-Path $root 'upstream\start-workbuddy2api.cmd'
$upstreamStopScript = Join-Path $root 'upstream\stop-workbuddy2api.cmd'
if (Test-Path $upstreamScript) {
    Write-Host "[INFO] Starting the upstream workbuddy2api gateway service..." -ForegroundColor Cyan
    & cmd.exe /c $upstreamScript
}

# 5. Start the console and open the browser
# Display and browser need the connectable address: a wildcard bind (0.0.0.0 / ::) would build
# an invalid URL like http://:::7864 that no browser opens, which looks like the service is down.
$connectHost = Get-WbConnectHost $bindHost
Write-Host "[INFO] WorkBuddy Manager is ready: http://${connectHost}:${bindPort} (press Ctrl+C to exit)" -ForegroundColor Green
Start-Process "http://${connectHost}:${bindPort}"

try {
    # Use server/serve.py, not -m uvicorn: only it clears v6only when binding ::, so IPv4
    # (local virtual NICs / 127.0.0.1) can connect; uvicorn --host cannot.
    & $python -m server.serve --host $bindHost --port $bindPort --env-file .env
} finally {
    if (Test-Path $upstreamStopScript) {
        & cmd.exe /c $upstreamStopScript
    }
}
