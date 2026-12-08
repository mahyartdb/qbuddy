# WorkBuddy Manager - background service control (Windows / PowerShell)
#
#   powershell -ExecutionPolicy Bypass -File windows\service-tools.ps1 start    start in the background (logs in data\)
#   powershell -ExecutionPolicy Bypass -File windows\service-tools.ps1 stop     stop
#   powershell -ExecutionPolicy Bypass -File windows\service-tools.ps1 status   show status
#   powershell -ExecutionPolicy Bypass -File windows\service-tools.ps1 restart  restart
#
# Unlike start.ps1 (foreground; closing the window stops it), this detaches the server with
# Start-Process so it survives the terminal; logs go to data\manager.out.log and data\manager.err.log.
param(
    [Parameter(Position = 0)]
    [ValidateSet('start', 'stop', 'status', 'restart')]
    [string]$Action = 'status'
)

# Project root is the parent folder (server/, web/out, .env); sibling scripts come from $scriptDir
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $scriptDir
# Python interpreter: bundled runtime (.runtime\python) first, uv venv (.venv) as fallback
. (Join-Path $scriptDir 'python-env.ps1')
$python = Get-WbPython -Root $root
$outLog = Join-Path $root 'data\manager.out.log'
$errLog = Join-Path $root 'data\manager.err.log'

# Bind host and port come from .env (the same setting start.ps1 reads)
$bindHost = '127.0.0.1'
$bindPort = '7864'
$envPath = Join-Path $root '.env'
if (Test-Path $envPath) {
    foreach ($line in Get-Content $envPath) {
        if ($line -match '^\s*WB_MANAGER_HOST\s*=\s*(\S+)') { $bindHost = $Matches[1] }
        elseif ($line -match '^\s*WB_MANAGER_PORT\s*=\s*(\S+)') { $bindPort = $Matches[1] }
    }
}
$port = [int]$bindPort

# Bind address -> connectable address (same rules as start.ps1 and the launcher's C# side):
# wildcards (0.0.0.0 / ::) and localhost map to 127.0.0.1 -- server/serve.py binds :: as
# dual-stack, so IPv4 loopback always works; any other IPv6 literal gets brackets.
function Get-WbConnectHost($addr) {
    $h = "$addr".Trim()
    if (-not $h) { return '127.0.0.1' }
    if ($h -match '^\[(.*)\]$') { $h = $Matches[1] }
    if ($h -eq '0.0.0.0' -or $h -eq '*' -or $h -eq '::' -or $h -eq '::0') { return '127.0.0.1' }
    if ($h -ieq 'localhost') { return '127.0.0.1' }
    if ($h -match ':') { return "[$h]" }
    return $h
}

function Get-ManagerProcess {
    $conns = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue
    if (-not $conns) { return @() }
    return @($conns.OwningProcess | Sort-Object -Unique | ForEach-Object {
        Get-Process -Id $_ -ErrorAction SilentlyContinue
    } | Where-Object { $_ })
}

function Stop-Manager {
    $upstreamStop = Join-Path $root 'upstream\stop-workbuddy2api.cmd'
    if (Test-Path $upstreamStop) {
        & cmd.exe /c $upstreamStop
    }

    $procs = Get-ManagerProcess
    if (-not $procs) { Write-Host "Nothing is listening on port $port; the Manager service is not running"; return }
    foreach ($proc in $procs) {
        Write-Host "Stopping PID $($proc.Id) ($($proc.ProcessName))"
        Stop-Process -Id $proc.Id -Force
    }
    Start-Sleep -Seconds 2
}

function Start-Manager {
    $upstreamStart = Join-Path $root 'upstream\start-workbuddy2api.cmd'
    if (Test-Path $upstreamStart) {
        Write-Host "Starting the upstream workbuddy2api service..."
        & cmd.exe /c $upstreamStart
    }

    if (Get-ManagerProcess) { Write-Host "Port $port is already in use; the service seems to be running (check with status)"; return }
    if (-not $python) {
        # Report once and return: falling through used to add a "Start-Process: cannot find the file"
        # error that hid the real cause.
        Write-Error "No usable Python environment found (.runtime\python or .venv); run windows\prepare.ps1 first"
        return
    }
    New-Item -ItemType Directory -Force (Join-Path $root 'data') | Out-Null
    # Chinese Windows defaults to GBK: without UTF-8 mode the thread reading docker logs (UTF-8) dies with a
    # UnicodeDecodeError, and the task log page loses the upstream logs. Children inherit these.
    $env:PYTHONUTF8 = '1'
    $env:PYTHONIOENCODING = 'utf-8'
    # Use server.serve, not -m uvicorn: only it clears v6only when binding :: (dual-stack), so
    # IPv4 (local virtual NICs / loopback) can connect.
    $uvicornArgs = @(
        '-m', 'server.serve',
        '--host', $bindHost,
        '--port', $bindPort,
        '--env-file', '.env'
    )
    $proc = Start-Process -FilePath $python -ArgumentList $uvicornArgs `
        -WorkingDirectory $root -WindowStyle Hidden `
        -RedirectStandardOutput $outLog -RedirectStandardError $errLog -PassThru
    Start-Sleep -Seconds 4
    if ($proc.HasExited) {
        Write-Host "Start failed (exit code $($proc.ExitCode)); tail of the error log:"
        Get-Content $errLog -Tail 20 -ErrorAction SilentlyContinue
        return
    }
    Write-Host "Started, PID $($proc.Id), log: $outLog"
}

switch ($Action) {
    'start'   { Start-Manager }
    'stop'    { Stop-Manager }
    'restart' { Stop-Manager; Start-Manager }
    'status'  {
        $procs = Get-ManagerProcess
        if ($procs) {
            $names = ($procs | ForEach-Object { "PID $($_.Id) ($($_.ProcessName))" }) -join ', '
            Write-Host "WorkBuddy Manager is running: $names"
            try {
                # A v6only :: listener is only reachable at [::1]; a hardcoded 127.0.0.1 probe would always fail
                $resp = Invoke-WebRequest -Uri "http://$(Get-WbConnectHost $bindHost):$port/api/healthz" -UseBasicParsing -TimeoutSec 5
                Write-Host "Health check: $($resp.StatusCode) $($resp.Content)"
            } catch {
                Write-Host "Health check failed: $($_.Exception.Message)"
            }
        } else {
            Write-Host 'WorkBuddy Manager is not running'
        }

        $upstreamStatus = Join-Path $root 'upstream\status-workbuddy2api.cmd'
        if (Test-Path $upstreamStatus) {
            Write-Host "Upstream status:"
            & cmd.exe /c $upstreamStatus
        }
    }
}
