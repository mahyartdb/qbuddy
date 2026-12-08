# WorkBuddy Manager - automatic updater (Windows)
param([switch]$AllowUnverified)
$ErrorActionPreference = 'Stop'
# Project root (server/, web/out, .env, upstream/) is the parent of windows\. Use $root for in-project
# paths; $scriptDir only for sibling scripts in this folder.
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $scriptDir
Set-Location $root

[System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12 -bor [System.Net.SecurityProtocolType]::Tls13

Write-Host "==================================================" -ForegroundColor Cyan
Write-Host "        WorkBuddy Manager automatic updater        " -ForegroundColor Cyan
Write-Host "==================================================" -ForegroundColor Cyan

# ── 1. Locate the user's download folders (targeted probes, no full-disk scan)─
function Get-SmartDownloadDirectories {
    $dirs = [System.Collections.Generic.List[string]]::new()

    # (1) Download folder set explicitly in .env
    $envPath = Join-Path $root '.env'
    if (Test-Path $envPath) {
        foreach ($line in Get-Content $envPath) {
            if ($line -match '^\s*WB_DOWNLOAD_DIR\s*=\s*(.+)$') {
                $customDir = $Matches[1].Trim().Trim('"').Trim("'")
                if (Test-Path $customDir) { $dirs.Add($customDir) }
            }
        }
    }

    # (2) Downloads folder from the registry User Shell Folders key (honours a relocated Downloads folder)
    try {
        $regKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders'
        $regVal = (Get-ItemProperty -Path $regKey -ErrorAction SilentlyContinue).'{374DE290-123F-4565-9164-39C4925E467B}'
        if ($regVal) {
            $realDownloads = [System.Environment]::ExpandEnvironmentVariables($regVal)
            if (Test-Path $realDownloads) {
                if (-not $dirs.Contains($realDownloads)) { $dirs.Add($realDownloads) }
                $compSub = Join-Path $realDownloads 'Compressed'
                if ((Test-Path $compSub) -and (-not $dirs.Contains($compSub))) { $dirs.Add($compSub) }
            }
        }
    } catch {}

    # (3) IDM download folders from its registry settings, if installed
    try {
        $idmKey = 'HKCU:\Software\DownloadManager'
        $idmProps = Get-ItemProperty -Path $idmKey -ErrorAction SilentlyContinue
        if ($idmProps) {
            if ($idmProps.SavePathCompressed -and (Test-Path $idmProps.SavePathCompressed) -and (-not $dirs.Contains($idmProps.SavePathCompressed))) {
                $dirs.Add($idmProps.SavePathCompressed)
            }
            if ($idmProps.SavePath -and (Test-Path $idmProps.SavePath) -and (-not $dirs.Contains($idmProps.SavePath))) {
                $dirs.Add($idmProps.SavePath)
            }
        }
    } catch {}

    # (4) Default Downloads folder under the user profile (fallback)
    $defaultDownloads = Join-Path ([Environment]::GetFolderPath('UserProfile')) 'Downloads'
    if (Test-Path $defaultDownloads) {
        if (-not $dirs.Contains($defaultDownloads)) { $dirs.Add($defaultDownloads) }
        $compDef = Join-Path $defaultDownloads 'Compressed'
        if ((Test-Path $compDef) -and (-not $dirs.Contains($compDef))) { $dirs.Add($compDef) }
    }

    # (5) Project root (package dropped or saved here)
    if (-not $dirs.Contains($root)) { $dirs.Add($root) }

    return $dirs
}

function Find-LocalPackage {
    param(
        [string[]]$searchDirectories,
        [string]$targetVersion
    )
    foreach ($d in $searchDirectories) {
        if (-not (Test-Path $d)) { continue }
        # Only official .tar.gz names; size and temp-suffix filters weed out partial downloads
        $candidates = Get-ChildItem -Path $d -Filter "workbuddy-manager-*.tar.gz" -Recurse -Depth 2 -ErrorAction SilentlyContinue | `
            Where-Object {
                $_.Length -gt 5000000 -and `
                -not (Test-Path "$($_.FullName).crdownload") -and `
                -not (Test-Path "$($_.FullName).tmp") -and `
                -not (Test-Path "$($_.FullName).part") -and `
                -not (Test-Path "$($_.FullName).partial") -and `
                -not (Test-Path "$($_.FullName).download")
            } | Sort-Object LastWriteTime -Descending
        
        foreach ($c in $candidates) {
            if ($targetVersion) {
                if ($c.Name -match [regex]::Escape($targetVersion)) { return $c }
            } else {
                return $c
            }
        }
    }
    return $null
}

# ── 2. Version lookup without the GitHub API (avoids the 403 rate limit)──

# GitHub mirror (issue #216): direct github.com / api.github.com access often times out on machines in mainland China.
# gh-proxy type services take "mirror base + full original URL". Used only when configured;
# **no token is ever sent** through a mirror (it forwards the request to a third party).
function Get-GitHubMirror {
    $raw = $env:WB_GITHUB_MIRROR
    if (-not $raw) {
        # A mirror set in the web panel lives in the database; this standalone script only sees .env.
        $envPath = Join-Path $root '.env'
        if (Test-Path $envPath) {
            foreach ($line in Get-Content $envPath) {
                if ($line -match '^\s*WB_GITHUB_MIRROR\s*=\s*(.+)$') {
                    $raw = $Matches[1].Trim().Trim('"').Trim("'")
                    break
                }
            }
        }
    }
    if (-not $raw) { return '' }
    $raw = $raw.Trim()
    if ($raw -notmatch '^https?://') { $raw = 'https://' + $raw }
    if ($raw -notmatch '^https?://[^/?#]+') { return '' }
    # Base + full original URL: a query string or fragment would build an error page, so reject it
    if ($raw -match '[?#]') { return '' }
    return $raw.TrimEnd('/') + '/'
}

function New-MirrorUrl {
    param([string]$Url, [string]$Mirror)
    if (-not $Mirror) { return $Url }
    if ($Url -notmatch '^https://(github\.com|api\.github\.com|codeload\.github\.com|raw\.githubusercontent\.com|objects\.githubusercontent\.com)/') {
        return $Url
    }
    return "$Mirror$Url"
}

$mirrorBase = Get-GitHubMirror

function Get-LatestGitHubTag {
    $proxyList = [System.Collections.Generic.List[string]]::new()
    if ($env:HTTPS_PROXY) { $proxyList.Add($env:HTTPS_PROXY) }
    if ($env:ALL_PROXY -and -not $proxyList.Contains($env:ALL_PROXY)) { $proxyList.Add($env:ALL_PROXY) }
    foreach ($dp in @('http://127.0.0.1:7897', 'http://127.0.0.1:7890', 'http://127.0.0.1:10809')) {
        if (-not $proxyList.Contains($dp)) { $proxyList.Add($dp) }
    }
    $proxyList.Add('')

    $curlExe = (Get-Command curl.exe -ErrorAction SilentlyContinue).Source

    # Method 0: Releases API through the mirror (mirrors proxy api.github.com, no web-page restriction)
    if ($mirrorBase) {
        try {
            $apiParams = @{
                Uri = "$mirrorBase" + 'https://api.github.com/repos/mahyartdb/qbuddy/releases/latest'
                Headers = @{"User-Agent"="workbuddy-updater"}
                TimeoutSec = 15
            }
            $res = Invoke-RestMethod @apiParams
            if ($res.tag_name) {
                $digest = ''
                foreach ($a in @($res.assets)) {
                    if ($a.name -like '*.tar.gz') { $digest = "$($a.digest)" }
                }
                return @{ Tag = $res.tag_name; Proxy = ''; Digest = $digest }
            }
        } catch {
            Write-Host "[WARN] Version check via mirror failed, falling back to direct: $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }

    # Method 1: HEAD on github.com, read the redirect Location (no 60 req/h API limit)
    # Note: gh-proxy-style mirrors serve only release assets and return 403 for web pages,
    #       so this one **never uses the mirror**.
    if ($curlExe) {
        foreach ($p in $proxyList) {
            try {
                $cArgs = @('-s', '-I', '--connect-timeout', '4')
                if ($p) { $cArgs += @('-x', $p) }
                $cArgs += 'https://github.com/mahyartdb/qbuddy/releases/latest'
                $lines = & $curlExe $cArgs
                foreach ($line in $lines) {
                    if ($line -match 'location:\s*.*?/releases/tag/([^\r\n/?#]+)') {
                        $foundTag = $Matches[1].Trim()
                        if ($foundTag) {
                            return @{ Tag = $foundTag; Proxy = $p }
                        }
                    }
                }
            } catch {}
        }
    }

    # Method 2: git ls-remote for the newest tag (sorted as real .NET versions, no API limit)
    try {
        $tags = git ls-remote --tags origin
        if ($tags) {
            $parsedList = @()
            foreach ($line in $tags) {
                if ($line -match 'refs/tags/(v?(\d+\.\d+\.\d+[\w\.\-]*))$') {
                    $rawTag = $Matches[1]
                    $coreVer = $Matches[2].Split('-')[0]
                    try {
                        $parsedList += [PSCustomObject]@{
                            Tag = $rawTag
                            SemVer = [version]$coreVer
                        }
                    } catch {}
                }
            }
            if ($parsedList.Count -gt 0) {
                $best = $parsedList | Sort-Object SemVer -Descending | Select-Object -First 1
                return @{ Tag = $best.Tag; Proxy = '' }
            }
        }
    } catch {}

    # Method 3: API as last resort
    foreach ($p in $proxyList) {
        try {
            $apiParams = @{
                Uri = "https://api.github.com/repos/mahyartdb/qbuddy/releases/latest"
                Headers = @{"User-Agent"="PowerShell"}
                TimeoutSec = 4
            }
            if ($p) { $apiParams['Proxy'] = $p }
            $res = Invoke-RestMethod @apiParams
            if ($res.tag_name) {
                # Also grab the package digest for the post-download check (same value as on the Releases page)
                $digest = ''
                foreach ($a in @($res.assets)) {
                    if ($a.name -like '*.tar.gz') { $digest = "$($a.digest)" }
                }
                return @{ Tag = $res.tag_name; Proxy = $p; Digest = $digest }
            }
        } catch {}
    }

    return $null
}

# ── 3. Release package integrity check (sha256)────────────────────────────
function Test-PackageDigest {
    param(
        [string]$archivePath,
        # Release-page digest, e.g. "sha256:abc..."; only the GitHub API paths can supply it. The
        # API-free redirect path cannot, so the package is refused unless -AllowUnverified is given.
        [string]$expectedDigest
    )
    if (-not (Test-Path $archivePath)) { return $false }

    $actual = (Get-FileHash -Path $archivePath -Algorithm SHA256).Hash.ToLower()

    if ($expectedDigest -and $expectedDigest.StartsWith('sha256:')) {
        $want = $expectedDigest.Substring(7).Trim().ToLower()
        if ($actual -eq $want) {
            Write-Host "[SUCCESS] Package verified (sha256 matches the release page): $($actual.Substring(0,16))..." -ForegroundColor Green
            return $true
        }
        Write-Host "[ERROR] ❌ Package sha256 does not match the release page; installation refused." -ForegroundColor Red
        Write-Host "[ERROR]   Release page: $want" -ForegroundColor Red
        Write-Host "[ERROR]   Downloaded:   $actual" -ForegroundColor Red
        Write-Host "[ERROR]   Usually an incomplete download (download it again); if it never matches, do not install." -ForegroundColor Red
        return $false
    }

    if ($AllowUnverified) {
        Write-Host "[WARN] No release-page digest available; continuing due to -AllowUnverified (cannot prove the package was not swapped)." -ForegroundColor Yellow
        Write-Host "[WARN] Local sha256: $actual" -ForegroundColor Yellow
        return $true
    }
    Write-Host "[ERROR] No release-page digest available, so the package cannot be verified; installation refused." -ForegroundColor Red
    Write-Host "[INFO] Local sha256: $actual" -ForegroundColor Cyan
    Write-Host "[INFO] Retry once the GitHub API is reachable; add -AllowUnverified only if you are sure the package came from the official release page." -ForegroundColor DarkGray
    return $false
}

# ── 4. Version comparison and confirmation ─────────────────────────────────
$currentVer = "unknown"
$verFile = Join-Path $root '.version'
if (Test-Path $verFile) {
    $currentVer = (Get-Content $verFile -Raw).Trim()
}
Write-Host "[INFO] Local version: $currentVer" -ForegroundColor White

Write-Host "[INFO] Fetching the latest GitHub release version..."
$tagInfo = Get-LatestGitHubTag
$latestVer = if ($tagInfo) { $tagInfo.Tag } else { $null }
$detectedProxy = if ($tagInfo) { $tagInfo.Proxy } else { if ($env:HTTPS_PROXY) { $env:HTTPS_PROXY } else { 'http://127.0.0.1:7897' } }

$searchDirs = Get-SmartDownloadDirectories
$existingPkg = Find-LocalPackage -searchDirectories $searchDirs -targetVersion $null

# Offline but a local package exists: take the version from its file name
if (-not $latestVer -and $existingPkg) {
    if ($existingPkg.Name -match 'workbuddy-manager-(v?\d+\.\d+\.\d+[\w\.\-]*)\.tar\.gz') {
        $latestVer = $Matches[1]
        Write-Host "[INFO] Version identified from a local offline package: $latestVer" -ForegroundColor Yellow
    } else {
        $latestVer = "offline package"
    }
}

# Offline with no local package: offer the panel's one-click update or a manual download
if (-not $latestVer -and -not $existingPkg) {
    Write-Host "[WARN] Cannot reach GitHub and no offline package was found in the usual folders." -ForegroundColor Yellow
    Write-Host "[INFO] Folders searched: $($searchDirs -join ' | ')" -ForegroundColor DarkGray
    Write-Host "[TIP] You can also sign in to the web panel and update directly from System settings > One-click update." -ForegroundColor Cyan
    $openBrowser = Read-Host "Open the GitHub Releases page in the browser to download manually? (Y/n)"
    if ($openBrowser -ne 'n' -and $openBrowser -ne 'N') {
        Start-Process "https://github.com/mahyartdb/qbuddy/releases"
        Write-Host "[WAIT] Watching the download folders (the tar.gz is picked up automatically once downloaded)..." -ForegroundColor Cyan
        
        $startTime = [DateTime]::Now
        while ($true) {
            Start-Sleep -Seconds 2
            $detected = Find-LocalPackage -searchDirectories $searchDirs -targetVersion $null
            if ($detected -and ($detected.LastWriteTime -gt $startTime.AddMinutes(-5))) {
                $existingPkg = $detected
                if ($detected.Name -match 'workbuddy-manager-(v?\d+\.\d+\.\d+[\w\.\-]*)\.tar\.gz') {
                    $latestVer = $Matches[1]
                } else {
                    $latestVer = "offline package"
                }
                break
            }
            if (([DateTime]::Now - $startTime).TotalSeconds -gt 300) {
                Write-Host "[ERROR] Timed out waiting for the download; update cancelled." -ForegroundColor Red
                exit 1
            }
        }
    } else {
        exit 1
    }
}

Write-Host "[INFO] Latest release version: $latestVer" -ForegroundColor Green

if ($currentVer -eq $latestVer) {
    Write-Host "[INFO] Already on the latest version ($currentVer)." -ForegroundColor Green
    $reinstall = Read-Host "Force a reinstall and overwrite anyway? (y/N)"
    if ($reinstall -ne 'y' -and $reinstall -ne 'Y') {
        Write-Host "[INFO] Exited without making any changes."
        exit 0
    }
}

# ── 5. Fetch the package and verify its digest ───────────────────────────────
$tempTar = Join-Path $root "update_temp.tar.gz"
if (Test-Path $tempTar) { Remove-Item $tempTar -Force }

$targetPkg = Find-LocalPackage -searchDirectories $searchDirs -targetVersion $latestVer
# Digest captured with the GitHub API lookup (sha256:...); empty on the API-free path
$expectedDigest = if ($tagInfo -and $tagInfo.Digest) { "$($tagInfo.Digest)" } else { '' }

# The API-free version lookup (HEAD/redirect) returns no digest, but **the digest check must not
# be skipped**: ask the Releases API once more for asset.digest. If that fails too, the digest check
# below refuses the install (unless -AllowUnverified is given) -- "a same-named package happens to sit
# in the local download folder" is the most realistic poisoning path, so it must not pass by default.
if (-not $expectedDigest -and $latestVer) {
    try {
        $apiUrl = "https://api.github.com/repos/mahyartdb/qbuddy/releases/tags/$latestVer"
        $apiTargets = @()
        if ($mirrorBase) { $apiTargets += (New-MirrorUrl -Url $apiUrl -Mirror $mirrorBase) }
        $apiTargets += $apiUrl
        $release = $null
        foreach ($target in $apiTargets) {
            try {
                $release = Invoke-RestMethod -Uri $target -TimeoutSec 15 -Headers @{
                    'User-Agent' = 'workbuddy-updater'
                    'Accept' = 'application/vnd.github+json'
                }
                break
            } catch {}
        }
        if (-not $release) { throw 'No Releases API endpoint could be reached' }
        foreach ($asset in $release.assets) {
            if ($asset.name -like 'workbuddy-manager-*.tar.gz' -and $asset.digest) {
                $expectedDigest = [string]$asset.digest
                Write-Host "[INFO] Release-page digest obtained: $expectedDigest" -ForegroundColor DarkGray
                break
            }
        }
    } catch {
        Write-Host "[WARN] Could not get the digest from the GitHub API: $($_.Exception.Message)" -ForegroundColor Yellow
    }
}

if ($targetPkg) {
    Write-Host "[INFO] Local release package found: $($targetPkg.FullName)" -ForegroundColor Green
    Copy-Item -Path $targetPkg.FullName -Destination $tempTar -Force
} else {
    $tarUrl = "https://github.com/mahyartdb/qbuddy/releases/download/$latestVer/workbuddy-manager-$latestVer.tar.gz"
    $curlExe = (Get-Command curl.exe -ErrorAction SilentlyContinue).Source
    $downloadSuccess = $false

    # Attempt 1: silent download with curl.exe
    # Mirror first when configured, then direct: mirrors can be flaky and must not block updates.
    if ($curlExe) {
        $downloadTargets = @()
        if ($mirrorBase) { $downloadTargets += (New-MirrorUrl -Url $tarUrl -Mirror $mirrorBase) }
        $downloadTargets += $tarUrl
        foreach ($dlUrl in $downloadTargets) {
            if ($mirrorBase -and $dlUrl -ne $tarUrl) {
                Write-Host "[INFO] Trying to download the official release package via the mirror ($latestVer)..." -ForegroundColor Cyan
            } else {
                Write-Host "[INFO] Trying to download the official release package in the background ($latestVer)..." -ForegroundColor Cyan
            }
            $cArgsBase = @('-L', '--fail', '--connect-timeout', '10')
            if ($detectedProxy) { $cArgsBase += @('-x', $detectedProxy) }

            & $curlExe ($cArgsBase + @('-o', $tempTar, $dlUrl))

            if ($LASTEXITCODE -eq 0 -and (Test-Path $tempTar) -and ((Get-Item $tempTar).Length -gt 5000000)) {
                $downloadSuccess = $true
                Write-Host "[SUCCESS] Release package downloaded." -ForegroundColor Green
                break
            }
            Remove-Item $tempTar -Force -ErrorAction SilentlyContinue
            if ($dlUrl -ne $tarUrl) {
                Write-Host "[WARN] Mirror download failed, falling back to direct..." -ForegroundColor Yellow
            }
        }
    }

    # Browser download: open the link and watch the download folders
    if (-not $downloadSuccess) {
        Write-Host "[WARN] Command-line download blocked; opening the official release package link in the browser..." -ForegroundColor Yellow
        Start-Process $tarUrl

        Write-Host "[WAIT] Watching the download folders (the tar.gz is picked up automatically once downloaded)..." -ForegroundColor Cyan

        $watchTimeoutSeconds = 300
        $startTime = [DateTime]::Now

        while (-not (Test-Path $tempTar)) {
            Start-Sleep -Seconds 2

            if (([DateTime]::Now - $startTime).TotalSeconds -gt $watchTimeoutSeconds) {
                Write-Host "[ERROR] Timed out waiting for the download; operation cancelled." -ForegroundColor Red
                exit 1
            }

            $detected = Find-LocalPackage -searchDirectories $searchDirs -targetVersion $latestVer
            if ($detected -and ($detected.LastWriteTime -gt $startTime.AddMinutes(-5))) {
                try {
                    $stream = [System.IO.File]::Open($detected.FullName, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::None)
                    $stream.Dispose()
                    Write-Host "[SUCCESS] Download finished: $($detected.FullName)" -ForegroundColor Green
                    Copy-Item -Path $detected.FullName -Destination $tempTar -Force
                    break
                } catch {}
            }
        }
    }
}

# Only continue when the package sha256 matches the release page (no digest: refuse unless -AllowUnverified)
if (-not (Test-PackageDigest -archivePath $tempTar -expectedDigest $expectedDigest)) {
    Remove-Item $tempTar -Force -ErrorAction SilentlyContinue
    Write-Host "[ERROR] Package verification failed; the update was aborted. No files were changed." -ForegroundColor Red
    exit 1
}


# ── 6. Stop the service and confirm the overwrite───────────────────────
Write-Host ""
Write-Host "[CONFIRM] Package verified (sha256 is in the log above)!" -ForegroundColor Green
Write-Host "[CONFIRM] About to stop the running service, clear web/out and overwrite the core files with $latestVer." -ForegroundColor Yellow
Write-Host "[CONFIRM] The web panel service will be briefly offline during the update." -ForegroundColor Yellow
$confirmProceed = Read-Host "Continue with the update? (Y/n)"
if ($confirmProceed -eq 'n' -or $confirmProceed -eq 'N') {
    Remove-Item $tempTar -Force -ErrorAction SilentlyContinue
    Write-Host "[INFO] Update cancelled." -ForegroundColor DarkGray
    exit 0
}

# ── 7. Stop the running service ───────────────────────────────────
Write-Host "[INFO] Stopping the running service processes safely..." -ForegroundColor Yellow
$stopScript = Join-Path $scriptDir 'stop.ps1'
if (Test-Path $stopScript) { & $stopScript }

# ── 8. Back up the local Windows scripts (in windows\, found via $scriptDir)──
$backupDir = Join-Path $root '.tools\scripts_backup'
New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
$scriptsToProtect = @('start.ps1', 'stop.ps1', 'service-tools.ps1', 'start.cmd', 'stop.cmd', 'update.cmd', 'update.ps1')
foreach ($s in $scriptsToProtect) {
    $src = Join-Path $scriptDir $s
    if (Test-Path $src) { Copy-Item $src (Join-Path $backupDir $s) -Force }
}

# ── 9. Extract to staging and verify before replacing (existing files stay untouched on failure)─────────
Write-Host "[INFO] Extracting and verifying the release package safely..." -ForegroundColor Cyan

# Python interpreter: bundled runtime (.runtime\python) first, uv venv (.venv) as fallback
. (Join-Path $scriptDir 'python-env.ps1')
$pyExe = Get-WbPython -Root $root
if (-not $pyExe) {
    Write-Host '[ERROR] No usable Python environment found (.runtime\python or .venv); cannot extract the update package. Update aborted.' -ForegroundColor Red
    exit 1
}

$stage = Join-Path $root ('.tools\stage-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage -Force | Out-Null
$extractScript = Join-Path $root '.tools\extract_release.py'
New-Item -ItemType Directory -Path (Join-Path $root '.tools') -Force | Out-Null

# The extractor only writes **whitelisted** members to staging. Security rules, all required:
#   - reject .. / absolute paths / drive letters: the old string-prefix check was bypassed by `server/../.env`;
#   - reject symlinks / hard links / device nodes: they could redirect writes outside the install dir;
#   - resolve the target and confirm it is still inside staging.
$pyContent = @'
import tarfile, sys, os
from pathlib import Path

archive_path = sys.argv[1]
root_dir = Path(sys.argv[2]).resolve()

def inside(target, base):
    try:
        target.relative_to(base)
        return True
    except ValueError:
        return False

def fail(message):
    print("[extract] " + message, flush=True)
    raise SystemExit(2)

ALLOWED_PREFIX = ("web/out/", "server/", "deploy/", "docs/")
ALLOWED_FILE = (".version", "CHANGELOG.md", "README.md", "README.zh.md")

with tarfile.open(archive_path, "r:gz") as tf:
    for member in tf.getmembers():
        name = member.name.replace("\\", "/")
        parts = [p for p in name.split("/") if p not in ("", ".")]
        if not parts:
            continue
        if parts[0].startswith("workbuddy-manager-"):
            parts = parts[1:]
        if not parts:
            continue
        if any(p == ".." for p in parts) or ":" in parts[0]:
            fail("unsafe member: " + member.name)
        rel_path = "/".join(parts)
        if not (rel_path in ALLOWED_FILE or rel_path.startswith(ALLOWED_PREFIX)):
            continue
        target = (root_dir / rel_path).resolve()
        if not inside(target, root_dir):
            fail("path escapes staging: " + member.name)
        if member.issym() or member.islnk() or member.isdev():
            fail("unsupported member type: " + member.name)
        if member.isdir():
            target.mkdir(parents=True, exist_ok=True)
        elif member.isfile():
            target.parent.mkdir(parents=True, exist_ok=True)
            with tf.extractfile(member) as source, open(target, "wb") as dest:
                dest.write(source.read())
'@

[System.IO.File]::WriteAllText($extractScript, $pyContent, [System.Text.Encoding]::UTF8)

$extractExit = 0
try {
    & $pyExe $extractScript $tempTar $stage
    $extractExit = $LASTEXITCODE
} catch {
    $extractExit = 1
}
Remove-Item $extractScript -Force -ErrorAction SilentlyContinue

function Restore-Scripts {
    foreach ($s in $scriptsToProtect) {
        $bak = Join-Path $backupDir $s
        if (Test-Path $bak) { Copy-Item $bak (Join-Path $scriptDir $s) -Force }
    }
    Remove-Item $backupDir -Recurse -Force -ErrorAction SilentlyContinue
}

function Fail-Update([string]$message) {
    Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
    Restore-Scripts
    Write-Host "[ERROR] $message" -ForegroundColor Red
    Write-Host "[ERROR] Update aborted; no existing files were replaced." -ForegroundColor Red
    exit 1
}

if ($extractExit -ne 0) {
    Fail-Update "Extraction failed (exit code $extractExit): the package may be corrupt or tampered with"
}
# A missing required artifact means an incomplete package: never reach the replace phase
foreach ($need in @('server\main.py', 'web\out\index.html')) {
    if (-not (Test-Path (Join-Path $stage $need))) {
        Fail-Update "Release package is missing $need; refusing to replace"
    }
}

# Swap directories: rename the old one to .old, move the new one in, put the old one back on failure
function Replace-Dir([string]$incoming, [string]$target) {
    $old = "$target.old"
    if (Test-Path $old) { Remove-Item $old -Recurse -Force -ErrorAction SilentlyContinue }
    $hadOld = Test-Path $target
    if ($hadOld) { Move-Item -Path $target -Destination $old -Force }
    try {
        Move-Item -Path $incoming -Destination $target -Force
    } catch {
        if ($hadOld -and (Test-Path $old)) { Move-Item -Path $old -Destination $target -Force }
        throw
    }
    if (Test-Path $old) { Remove-Item $old -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host "[INFO] Replacing server/ and web/out/..." -ForegroundColor Cyan
try {
    Replace-Dir (Join-Path $stage 'server') (Join-Path $root 'server')
    if (Test-Path (Join-Path $stage 'web\out')) {
        Replace-Dir (Join-Path $stage 'web\out') (Join-Path $root 'web\out')
    }
} catch {
    Fail-Update "File replacement failed: $($_.Exception.Message)"
}

# Overwrite the other whitelisted items wholesale (deploy/docs are scripts and docs; a failure
# here does not block startup)
foreach ($item in @('deploy', 'docs', 'CHANGELOG.md', 'README.md', 'README.zh.md')) {
    $src = Join-Path $stage $item
    if (-not (Test-Path $src)) { continue }
    $dst = Join-Path $root $item
    if (Test-Path $dst) { Remove-Item $dst -Recurse -Force -ErrorAction SilentlyContinue }
    Copy-Item -Path $src -Destination $dst -Recurse -Force
}
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue

# .version is written only after every replacement succeeded (writing it earlier left new version
# numbers on old code)
[System.IO.File]::WriteAllText((Join-Path $root '.version'), $latestVer, (New-Object System.Text.UTF8Encoding($false)))

Remove-Item $tempTar -Force -ErrorAction SilentlyContinue
Write-Host "[INFO] Temporary package removed." -ForegroundColor DarkGray

# Restore the Windows scripts and re-quote paths with spaces in the upstream .cmd files
foreach ($s in $scriptsToProtect) {
    $bak = Join-Path $backupDir $s
    if (Test-Path $bak) { Copy-Item $bak (Join-Path $scriptDir $s) -Force }
}
Remove-Item $backupDir -Recurse -Force -ErrorAction SilentlyContinue

$upstreamCmds = @('upstream\start-workbuddy2api.cmd', 'upstream\status-workbuddy2api.cmd', 'upstream\stop-workbuddy2api.cmd')
foreach ($ucmd in $upstreamCmds) {
    $fullCmd = Join-Path $root $ucmd
    if (Test-Path $fullCmd) {
        $content = [System.IO.File]::ReadAllText($fullCmd)
        $content = $content.Replace('-FilePath $env:WB2API_EXE', '-FilePath \"$env:WB2API_EXE\"')
        $content = $content.Replace('-WorkingDirectory $env:WB2API_ROOT', '-WorkingDirectory \"$env:WB2API_ROOT\"')
        $content = $content.Replace('[IO.Path]::GetFullPath($env:WB2API_EXE)', '[IO.Path]::GetFullPath(\"$env:WB2API_EXE\")')
        [System.IO.File]::WriteAllText($fullCmd, $content)
    }
}

# ── 10. Sync Python dependencies ────────────────────────
Write-Host "[INFO] Syncing Python dependencies..." -ForegroundColor Cyan
$uvExe = Join-Path $root '.tools\uv\uv.exe'
$reqFile = Join-Path $root 'server\requirements.txt'

if ((Test-Path $reqFile) -and $pyExe) {
    if (Test-Path $uvExe) { & $uvExe pip install -r $reqFile --python $pyExe }
    else { & $pyExe -m pip install -r $reqFile }
}

Write-Host "==================================================" -ForegroundColor Green
Write-Host " [SUCCESS] WorkBuddy Manager updated to $latestVer " -ForegroundColor Green
Write-Host "==================================================" -ForegroundColor Green
Write-Host "[INFO] Personal configuration (.env, account authorization, database history) is intact." -ForegroundColor White

$startNow = Read-Host "Start the service now? (Y/n)"
if ($startNow -ne 'n' -and $startNow -ne 'N') {
    Write-Host "[INFO] Starting the service..." -ForegroundColor Cyan
    $startCmd = Join-Path $scriptDir 'start.cmd'
    Start-Process -FilePath "cmd.exe" -ArgumentList "/c", "`"$startCmd`""
}
