# WorkBuddy Manager - pre-start environment setup (Windows / PowerShell)
# Idempotent: ready steps are skipped. Called before start by start.ps1 and the desktop launcher.
$ErrorActionPreference = 'Stop'
# Project root (server/, web/out, .env, upstream/) is the parent of windows\. Use $root for in-project
# paths; $scriptDir only for sibling scripts in this folder.
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $scriptDir
Set-Location $root

[System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12 -bor [System.Net.SecurityProtocolType]::Tls13

# 1. Create .env from the template, or migrate an existing one
$envPath = Join-Path $root '.env'

function Normalize-EnvPathValue([string]$value) {
    return $value.Trim().Trim('"').Trim("'").Replace('\', '/').TrimStart('/').ToLowerInvariant()
}

function Convert-WindowsEnvContent([string]$content) {
    $rootSlash = ($root -replace '\\', '/')
    $lines = @($content -split "`r?`n")

    # Only migrate the repo template's Linux defaults to this install dir; user-set values stay.
    # WB_MANAGER_HOST is a user setting too: the template already defaults to 127.0.0.1, and a
    # 0.0.0.0 set in the launcher (LAN access) is deliberate, so never reset it to loopback on start
    # (issue #368: an unconditional rewrite here reverted a saved 0.0.0.0 to loopback after a
    # restart or autostart).
    # Tolerates the spellings old files actually use: /opt/..., opt/..., \\opt\\...
    $pathDefaults = @{
        'WB_AUTH_DIR' = @('/opt/workbuddy2api/auths', "$rootSlash/upstream/auths")
        'WB_UPSTREAM_CONFIG' = @('/opt/workbuddy2api/config.json', "$rootSlash/upstream/config.json")
        'WB_UPSTREAM_DIR' = @('/opt/workbuddy2api', "$rootSlash/upstream")
        'WB2API_START_SCRIPT' = @('/opt/workbuddy2api/start-workbuddy2api.cmd', "$rootSlash/upstream/start-workbuddy2api.cmd")
        'WB2API_STOP_SCRIPT' = @('/opt/workbuddy2api/stop-workbuddy2api.cmd', "$rootSlash/upstream/stop-workbuddy2api.cmd")
        'WB2API_LOG_FILE' = @('/opt/workbuddy2api/data/server.err.log', "$rootSlash/upstream/data/server.err.log")
        'WB_DATA_DIR' = @('/opt/workbuddy-manager/data', "$rootSlash/data")
        'WB_DB' = @('/opt/workbuddy-manager/data/manager.db', "$rootSlash/data/manager.db")
        'WB_USERS_FILE' = @('/opt/workbuddy-manager/data/users.json', "$rootSlash/data/users.json")
        'WB_STATIC_DIR' = @('/opt/workbuddy-manager/web/out', "$rootSlash/web/out")
    }

    $linuxUpstreamValues = @(
        (Normalize-EnvPathValue '/opt/workbuddy2api'),
        (Normalize-EnvPathValue '/opt/workbuddy2api/config.json')
    )
    $hasLinuxUpstreamDefault = $false
    foreach ($line in $lines) {
        if ($line -match '^\s*WB_UPSTREAM_(?:DIR|CONFIG)\s*=\s*(.*?)\s*$') {
            if ($linuxUpstreamValues -contains (Normalize-EnvPathValue $Matches[1])) {
                $hasLinuxUpstreamDefault = $true
                break
            }
        }
    }

    $changed = $false
    $seenKeys = @{}
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -notmatch '^\s*([A-Z0-9_]+)\s*=\s*(.*?)\s*$') { continue }
        $key = $Matches[1]
        $seenKeys[$key] = $true
        $value = $Matches[2].Trim().Trim('"').Trim("'")

        if ($pathDefaults.ContainsKey($key) -and
            (Normalize-EnvPathValue $value) -eq (Normalize-EnvPathValue $pathDefaults[$key][0])) {
            $lines[$i] = $key + '=' + $pathDefaults[$key][1]
            $changed = $true
        } elseif ($key -eq 'WB2API_MODE' -and $value.ToLowerInvariant() -eq 'docker' -and $hasLinuxUpstreamDefault) {
            $lines[$i] = 'WB2API_MODE=native'
            $changed = $true
        } elseif ($key -eq 'WB_SECURE_COOKIE' -and $value -eq 'auto') {
            $lines[$i] = 'WB_SECURE_COOKIE=false'
            $changed = $true
        }
    }

    # Packaged builds ship the native upstream: fill in missing keys with safe defaults for this
    # install dir. Existing values are left alone so an external upstream is not overridden.
    $nativeBundleReady = (Test-Path (Join-Path $root 'upstream\wb2api.exe')) -and
        (Test-Path (Join-Path $root 'upstream\start-workbuddy2api.cmd'))
    if ($nativeBundleReady) {
        $nativeDefaults = [ordered]@{
            'WB2API_MODE' = 'native'
            'WB_AUTH_DIR' = "$rootSlash/upstream/auths"
            'WB_UPSTREAM_CONFIG' = "$rootSlash/upstream/config.json"
            'WB_UPSTREAM_DIR' = "$rootSlash/upstream"
            'WB2API_START_SCRIPT' = "$rootSlash/upstream/start-workbuddy2api.cmd"
            'WB2API_STOP_SCRIPT' = "$rootSlash/upstream/stop-workbuddy2api.cmd"
            'WB2API_LOG_FILE' = "$rootSlash/upstream/data/server.err.log"
            'WB_DATA_DIR' = "$rootSlash/data"
            'WB_DB' = "$rootSlash/data/manager.db"
            'WB_USERS_FILE' = "$rootSlash/data/users.json"
            'WB_STATIC_DIR' = "$rootSlash/web/out"
        }
        foreach ($entry in $nativeDefaults.GetEnumerator()) {
            if (-not $seenKeys.ContainsKey($entry.Key)) {
                $lines += $entry.Key + '=' + $entry.Value
                $changed = $true
            }
        }
    }

    if ($changed) {
        Write-Host '[MIGRATE] Legacy Linux/Docker template defaults migrated to Windows native paths; custom settings left unchanged.' -ForegroundColor Yellow
    }
    return ($lines -join [Environment]::NewLine)
}

if (-not (Test-Path $envPath)) {
    $envExample = Join-Path $root '.env.example'
    if (Test-Path $envExample) {
        Write-Host "[INIT] First run: generating the Windows config file from the template..." -ForegroundColor Cyan
        $envContent = Get-Content $envExample -Raw -Encoding UTF8
        $envContent = Convert-WindowsEnvContent $envContent
        [System.IO.File]::WriteAllText($envPath, $envContent, (New-Object System.Text.UTF8Encoding($false)))
    }
} else {
    # An overwrite install keeps .env: migrate only Linux paths and modes still at template defaults.
    $existingEnv = Get-Content $envPath -Raw -Encoding UTF8
    $migratedEnv = Convert-WindowsEnvContent $existingEnv
    if ($migratedEnv -cne $existingEnv) {
        [System.IO.File]::WriteAllText($envPath, $migratedEnv, (New-Object System.Text.UTF8Encoding($false)))
    }
}

# 2. Create the upstream config.json when missing
$upstreamCfg = Join-Path $root 'upstream\config.json'
if (-not (Test-Path $upstreamCfg)) {
    $exampleCfg = Join-Path $root 'upstream\config.example.json'
    if (Test-Path $exampleCfg) {
        Write-Host "[INIT] First run: initializing the upstream gateway config.json with a random API key..." -ForegroundColor Cyan
        $cfgJson = Get-Content $exampleCfg -Raw | ConvertFrom-Json
        $cfgJson.api_key = 'wbk_' + [System.Guid]::NewGuid().ToString('N')
        $cfgText = $cfgJson | ConvertTo-Json -Depth 10
        [System.IO.File]::WriteAllText($upstreamCfg, $cfgText, (New-Object System.Text.UTF8Encoding($false)))
    }
}

# 3. Ensure the required folders exist
$needDirs = @('data', 'upstream\auths', 'upstream\data')
foreach ($nd in $needDirs) {
    $fullNd = Join-Path $root $nd
    if (-not (Test-Path $fullNd)) { New-Item -ItemType Directory -Path $fullNd -Force | Out-Null }
}

# 4. Prepare the Python env: bundled runtime, then a uv venv, then the updater as a fallback
. (Join-Path $scriptDir 'python-env.ps1')
$python = Get-WbPython -Root $root
if (-not $python) {
    $uvExe = Join-Path $root '.tools\uv\uv.exe'
    if (Test-Path $uvExe) {
        Write-Host "[INIT] First run: building an isolated Python 3.11 environment..." -ForegroundColor Cyan
        & $uvExe venv .venv --python 3.11
        $python = Join-Path $root '.venv\Scripts\python.exe'
        if (-not (Test-Path $python)) { throw "[ERROR] Virtual environment creation failed; check the network and retry (windows\prepare.ps1)" }
        & $uvExe pip install -r (Join-Path $root 'server\requirements.txt') --python $python
    } else {
        Write-Host "[INIT] Running the updater to sync dependencies and frontend assets..." -ForegroundColor Yellow
        & (Join-Path $scriptDir 'update.ps1')
        $python = Get-WbPython -Root $root
    }
}

# 5. Dependency sanity check: reinstall when key packages fail to import (broken or partial install)
if ($python) {
    & $python -c "import fastapi, uvicorn" 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Write-Host "[INIT] Python dependencies are incomplete; installing requirements.txt ..." -ForegroundColor Yellow
        $reqFile = Join-Path $root 'server\requirements.txt'
        $uvExe = Join-Path $root '.tools\uv\uv.exe'
        if (Test-Path $uvExe) { & $uvExe pip install -r $reqFile --python $python }
        else { & $python -m pip install -r $reqFile }
    }
}

# 6. Fetch the frontend build when web\out\index.html is missing
$webIndex = Join-Path $root 'web\out\index.html'
if (-not (Test-Path $webIndex)) {
    Write-Host "[WARN] Frontend page bundle not downloaded yet; running the updater to fetch it..." -ForegroundColor Yellow
    & (Join-Path $scriptDir 'update.ps1')
}

Write-Host "[PREP] Environment ready." -ForegroundColor Green
