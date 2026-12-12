# WorkBuddy Manager - Windows installer build script
#
# Builds the single-file installer WorkBuddyManagerSetup.exe from source (embeds a runnable project,
# a bundled Python runtime and the upstream gateway binary; the target needs nothing preinstalled).
#
# Third-party sources and release notes:
# - Python comes from Astral's python-build-standalone by default: CPython 3.11, Windows x64
#   MSVC, install_only_stripped; the newest matching asset is resolved first, with the pinned
#   3.11.17+20261009 as the fallback. The actual build URL is printed in the build log, and
#   LICENSE.txt must ship with the runtime.
# - The upstream gateway source tarball is downloaded from a fixed Release asset and compiled
#   locally with Go from ./cmd/server; no upstream prebuilt wb2api.exe is downloaded, and
#   upstream/LICENSE ships in the payload.
# - The installer has no Authenticode signature, so Windows SmartScreen may warn.
# - The installer does not update itself; a new version needs a new installer and an overwrite
#   install, which keeps personal data.
#
# Usage (from the repository root):=17 # Options:
#   powershell -ExecutionPolicy Bypass -File windows\launcher\build.ps1
# Options:
#   -SkipUpstream  do not bundle the upstream gateway (skip the source download and wb2api.exe build)
#   -SkipRuntime   do not bundle a Python runtime (embed uv.exe instead; first start prepares it online)
#   -RefreshRuntime ignore the project cache and download/prepare the Python runtime again
#   -ForceWeb      force a frontend rebuild
param(
    [switch]$SkipUpstream,
    [switch]$SkipRuntime,
    [switch]$RefreshRuntime,
    [switch]$ForceWeb
)

$ErrorActionPreference = 'Stop'
# The script lives in windows\launcher\; the repository root is two levels up
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent (Split-Path -Parent $scriptDir)
$distDir = Join-Path $scriptDir 'dist'
$stageDir = Join-Path $env:TEMP ('wb-payload-' + [Guid]::NewGuid().ToString('N'))
$runtimeCacheDir = Join-Path $repoRoot '.tools\cache\python-runtime'
$runtimeCachePython = Join-Path $runtimeCacheDir 'python'
$runtimeCacheMeta = Join-Path $runtimeCacheDir 'cache.json'
$webCacheMeta = Join-Path $repoRoot '.tools\cache\web-build.json'
$upstreamCacheMeta = Join-Path $repoRoot '.tools\cache\upstream-build.json'
$buildScriptPath = Join-Path $scriptDir 'build.ps1'
$WebBuildRecipeVersion = '3'
$UpstreamBuildRecipeVersion = '2'
$RuntimeBuildRecipeVersion = '3'

$UpstreamSrcUrl = 'https://github.com/mahyartdb/qbuddy/releases/download/upstream-src/workbuddy2api-src.tar.gz'
$UvUrl = 'https://github.com/astral-sh/uv/releases/latest/download/uv-x86_64-pc-windows-msvc.zip'
$GoToolchainUrl = 'https://go.dev/dl/go1.27.0.windows-amd64.zip'
# Use the Windows built-in bsdtar: a GNU tar on PATH treats C:\ paths as "remote host:path"
$TarExe = Join-Path $env:WINDIR 'System32\tar.exe'

function Write-Step($message) { Write-Host ('[BUILD] ' + $message) -ForegroundColor Cyan }
function Write-Warn2($message) { Write-Host ('[WARN]  ' + $message) -ForegroundColor Yellow }

function Invoke-Curl($url, $outPath) {
    & curl.exe -sL --fail --connect-timeout 20 -o $outPath $url
    if ($LASTEXITCODE -ne 0) { throw ('Download failed: ' + $url) }
}

# robocopy exit codes 0-7 are success (1 = files copied); errors start at 8
function Copy-Tree($source, $destination, $excludeDirs = @(), $excludeFiles = @()) {
    $rcArgs = @($source, $destination, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/NP')
    foreach ($d in $excludeDirs) { $rcArgs += @('/XD', $d) }
    foreach ($f in $excludeFiles) { $rcArgs += @('/XF', $f) }
    & robocopy @rcArgs | Out-Null
    if ($LASTEXITCODE -ge 8) { throw ('robocopy failed (' + $source + ' -> ' + $destination + ', exit code ' + $LASTEXITCODE + ')') }
}

function Get-FileSha256($path) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return '' }
    return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

# Stable fingerprint of a build input tree: path + file SHA256; skips generated files and runtime data.
function Get-TreeHash($rootPath, $excludeRegex = @()) {
    if (-not (Test-Path -LiteralPath $rootPath -PathType Container)) { return '' }
    $rootFull = (Resolve-Path -LiteralPath $rootPath).Path.TrimEnd('\', '/')
    $entries = New-Object System.Collections.Generic.List[string]
    $pending = New-Object 'System.Collections.Generic.Queue[string]'
    $pending.Enqueue($rootFull)

    while ($pending.Count -gt 0) {
        $current = $pending.Dequeue()
        foreach ($item in @(Get-ChildItem -LiteralPath $current -Force -ErrorAction Stop)) {
            $relative = $item.FullName.Substring($rootFull.Length).TrimStart('\', '/') -replace '\\', '/'
            $excluded = $false
            foreach ($pattern in $excludeRegex) {
                if ($relative -match $pattern) { $excluded = $true; break }
            }
            if ($excluded) { continue }
            if ($item.PSIsContainer) {
                if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
                $pending.Enqueue($item.FullName)
                continue
            }
            [void]$entries.Add($relative + '=' + (Get-FileSha256 $item.FullName))
        }
    }

    $canonical = [string]::Join("`n", @($entries | Sort-Object))
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        return [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($canonical))).Replace('-', '').ToLowerInvariant()
    } finally { $sha.Dispose() }
}

function Read-CacheMeta($path) {
    try {
        if (Test-Path $path) { return (Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json) }
    } catch { }
    return $null
}

function Write-CacheMeta($path, $data) {
    $parent = Split-Path -Parent $path
    New-Item -ItemType Directory $parent -Force | Out-Null
    [System.IO.File]::WriteAllText($path, ($data | ConvertTo-Json),
        (New-Object System.Text.UTF8Encoding($false)))
}

function Get-RequirementsHash {
    $requirements = Join-Path $repoRoot 'server\requirements.txt'
    if (-not (Test-Path $requirements)) { throw ('Requirements file missing: ' + $requirements) }
    return (Get-FileHash $requirements -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Assert-PythonRuntimeLicense($pyDir) {
    $licensePath = Join-Path $pyDir 'LICENSE.txt'
    if (-not (Test-Path -LiteralPath $licensePath -PathType Leaf)) {
        throw ('Python runtime is missing its license file: ' + $licensePath)
    }
}

# On a cache hit, verify the requirements hash and import the key packages so a broken cache is not reused
function Find-CachedPythonRuntime($requirementsHash, $runtimeSourceUrl, $recipeVersion, $buildScriptHash) {
    if ($RefreshRuntime -or -not (Test-Path $runtimeCacheMeta) -or
        -not (Test-Path (Join-Path $runtimeCachePython 'python.exe'))) { return $null }
    try {
        $meta = Read-CacheMeta $runtimeCacheMeta
        $sourceMatches = $meta -and $meta.source_url -eq $runtimeSourceUrl
        if ($meta -and $meta.source_url -like 'local:*') {
            $localSource = $meta.source_url.Substring(6)
            $sourceMatches = (Test-Path (Join-Path $localSource 'python.exe')) -and
                $meta.source_executable_sha256 -eq (Get-FileSha256 (Join-Path $localSource 'python.exe'))
        }
        if (-not $meta -or $meta.requirements_sha256 -ne $requirementsHash -or
            -not $sourceMatches -or $meta.recipe_version -ne $recipeVersion -or
            $meta.build_script_sha256 -ne $buildScriptHash) { return $null }
        Assert-PythonRuntimeLicense $runtimeCachePython
        $pythonExe = Join-Path $runtimeCachePython 'python.exe'
        & $pythonExe -c 'import fastapi, uvicorn' 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) { return $runtimeCachePython }
        Write-Warn2 'Python runtime cache is missing key dependencies; preparing it again'
    } catch {
        Write-Warn2 ('Python runtime cache is invalid; preparing it again: ' + $_.Exception.Message)
    }
    return $null
}

# Cache the prepared runtime in the project; a cache write failure does not fail the build
function Save-PythonRuntimeCache($pythonRoot, $requirementsHash, $sourceUrl, $recipeVersion, $buildScriptHash) {
    $cacheParent = Split-Path -Parent $runtimeCacheDir
    $tempCache = $runtimeCacheDir + '.tmp-' + [Guid]::NewGuid().ToString('N')
    try {
        New-Item -ItemType Directory $cacheParent -Force | Out-Null
        New-Item -ItemType Directory $tempCache -Force | Out-Null
        Copy-Tree $pythonRoot (Join-Path $tempCache 'python')
        $sourceExecutableHash = ''
        if ($sourceUrl -like 'local:*') {
            $sourceExecutableHash = Get-FileSha256 (Join-Path $sourceUrl.Substring(6) 'python.exe')
        }
        $meta = @{
            requirements_sha256 = $requirementsHash
            source_url = $sourceUrl
            source_executable_sha256 = $sourceExecutableHash
            recipe_version = $recipeVersion
            build_script_sha256 = $buildScriptHash
            cached_at = [DateTime]::UtcNow.ToString('o')
        }
        Write-CacheMeta (Join-Path $tempCache 'cache.json') $meta
        if (Test-Path $runtimeCacheDir) { Remove-Item $runtimeCacheDir -Recurse -Force }
        Move-Item $tempCache $runtimeCacheDir -Force | Out-Null
        return $runtimeCachePython
    } catch {
        Write-Warn2 ('Could not write the Python runtime cache (build continues): ' + $_.Exception.Message)
        Remove-Item $tempCache -Recurse -Force -ErrorAction SilentlyContinue
        return $pythonRoot
    }
}

# Preinstall dependencies and trim the runtime (shared by the download and local-reuse paths)
function Prepare-PythonRuntime($pyDir) {
    Write-Step 'Preinstalling Python dependencies (server\requirements.txt)...'
    & (Join-Path $pyDir 'python.exe') -m pip install --no-warn-script-location `
        --disable-pip-version-check -q -r (Join-Path $repoRoot 'server\requirements.txt')
    if ($LASTEXITCODE -ne 0) { throw 'Python dependency preinstall failed' }
    Trim-PythonRuntime $pyDir
    Assert-PythonRuntimeLicense $pyDir
}

# Scan uv-managed Pythons on this machine (old and new default locations); return the highest 3.11+
function Find-LocalUvPython {
    $roots = @(
        (Join-Path $env:APPDATA 'uv\python'),
        (Join-Path $env:LOCALAPPDATA 'uv\python')
    )
    if ($env:UV_PYTHON_INSTALL_DIR) { $roots = @($env:UV_PYTHON_INSTALL_DIR) + $roots }
    $best = $null
    $bestVer = $null
    foreach ($root in $roots) {
        if (-not (Test-Path $root)) { continue }
        foreach ($item in (Get-ChildItem $root -Directory -ErrorAction SilentlyContinue)) {
            if ($item.Name -notmatch '^cpython-3\.(\d+)\.(\d+)') { continue }
            if ([int]$Matches[1] -lt 11) { continue }
            if (-not (Test-Path (Join-Path $item.FullName 'python.exe'))) { continue }
            $ver = [version]('3.' + $Matches[1] + '.' + $Matches[2])
            if ($null -eq $bestVer -or $ver -gt $bestVer) { $best = $item.FullName; $bestVer = $ver }
        }
    }
    return $best
}

# Find an installed uv.exe (common install locations)
function Find-LocalUv {
    $cmd = Get-Command uv.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($p in @(
            (Join-Path $env:USERPROFILE '.local\bin\uv.exe'),
            (Join-Path $env:LOCALAPPDATA 'Programs\uv\uv.exe'),
            (Join-Path $env:USERPROFILE '.cargo\bin\uv.exe'))) {
        if (Test-Path $p) { return $p }
    }
    return $null
}

$buildScriptHash = Get-FileSha256 $buildScriptPath

# ── 1. Frontend static build ─────────────────────────────────────────
$webDir = Join-Path $repoRoot 'web'
$webOutDir = Join-Path $webDir 'out'
$webIndex = Join-Path $webOutDir 'index.html'
$webSourceHash = Get-TreeHash $webDir @('(^|/)(node_modules|\.next|out)(/|$)')
$webOutputHash = Get-TreeHash $webOutDir
$webMeta = Read-CacheMeta $webCacheMeta
$webCacheValid = (Test-Path $webIndex) -and -not $ForceWeb -and $webMeta -and
    $webMeta.source_sha256 -eq $webSourceHash -and
    $webMeta.output_sha256 -eq $webOutputHash -and
    $webMeta.build_script_sha256 -eq $buildScriptHash -and
    $webMeta.recipe_version -eq $WebBuildRecipeVersion
if (-not $webCacheValid) {
    Write-Step 'Building frontend static assets (npm ci + build:export)...'
    Push-Location $webDir
    try {
        # npm ci commonly fails when antivirus locks or denies the configured cache folder (EPERM) or
        # real-time scanning breaks the node_modules unpack (TAR_ENTRY_ERROR): retry once with a clean
        # temp cache after removing the half-written node_modules
        # allow-remote: the lockfile resolves one package (react-obj-view) to a tarball URL,
        # which npm >= 12 refuses by default (EALLOWREMOTE)
        & npm ci --no-audit --no-fund --allow-remote=all
        if ($LASTEXITCODE -ne 0) {
            Write-Warn2 'npm ci failed (the cache folder may be busy or locked by antivirus); retrying with a temp cache...'
            if (Test-Path node_modules) {
                Remove-Item node_modules -Recurse -Force -ErrorAction SilentlyContinue
            }
            $fallbackCache = Join-Path $env:TEMP ('wb-npm-cache-' + [Guid]::NewGuid().ToString('N'))
            & npm ci --no-audit --no-fund --allow-remote=all --cache $fallbackCache
            if ($LASTEXITCODE -ne 0) { throw 'npm ci failed again with a temp cache; check the antivirus real-time scan settings for the project and npm cache folders' }
        }
        & npm run build:export
        if ($LASTEXITCODE -ne 0) { throw 'Frontend build failed' }
    } finally { Pop-Location }
    if (-not (Test-Path $webIndex)) { throw 'Frontend build output missing: web\out\index.html' }
    $webOutputHash = Get-TreeHash $webOutDir
    try {
        Write-CacheMeta $webCacheMeta @{
            source_sha256 = $webSourceHash
            output_sha256 = $webOutputHash
            build_script_sha256 = $buildScriptHash
            recipe_version = $WebBuildRecipeVersion
            cached_at = [DateTime]::UtcNow.ToString('o')
        }
    } catch {
        Write-Warn2 ('Could not write the frontend build cache metadata (build continues): ' + $_.Exception.Message)
    }
} else {
    Write-Step 'Frontend static build matches the cache fingerprint; skipping the build'
}

# Runtime trim: drop standard-library modules and debug symbols the target never uses
function Trim-PythonRuntime($pyDir) {
    foreach ($name in @('test', 'idlelib', 'lib2to3', 'turtledemo', 'ensurepip')) {
        $p = Join-Path $pyDir ('Lib\' + $name)
        if (Test-Path $p) { Remove-Item $p -Recurse -Force }
    }
    Get-ChildItem $pyDir -Recurse -Directory -Filter '__pycache__' -ErrorAction SilentlyContinue |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    Get-ChildItem $pyDir -Recurse -File -Include '*.pdb' -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction SilentlyContinue
    $sitePackages = Join-Path $pyDir 'Lib\site-packages'
    if (Test-Path $sitePackages) {
        Get-ChildItem $sitePackages -Recurse -Directory -Filter 'tests' -ErrorAction SilentlyContinue |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
        Get-ChildItem $sitePackages -Recurse -Directory -Filter '__pycache__' -ErrorAction SilentlyContinue |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
}
# python-build-standalone tags change every release: resolve latest first, fall back to the pinned one
function Resolve-PythonRuntimeUrl {
    $fallback = 'https://github.com/astral-sh/python-build-standalone/releases/download/20261009/cpython-3.11.17%2B20261009-x86_64-pc-windows-msvc-install_only_stripped.tar.gz'
    try {
        $latest = & curl.exe -s --connect-timeout 10 'https://api.github.com/repos/astral-sh/python-build-standalone/releases/latest'
        if ($LASTEXITCODE -eq 0 -and $latest) {
            $joined = ($latest -join ' ')
            $m = [regex]::Match($joined, '"browser_download_url":\s*"(https://[^"]+cpython-3\.11[^"]*x86_64-pc-windows-msvc-install_only_stripped\.tar\.gz)"')
            if ($m.Success) { return $m.Groups[1].Value }
        }
    } catch { }
    return $fallback
}
# Use an existing Go on this machine; Find-GoToolchain downloads a portable toolchain when there is none
function Find-ExistingGoToolchain {
    $go = Get-Command go.exe -ErrorAction SilentlyContinue
    if ($go) { return $go.Source }
    $portable = Join-Path $repoRoot '.tools\go\bin\go.exe'
    if (Test-Path $portable) { return $portable }
    return $null
}

function Get-GoToolchainFingerprint($goExe) {
    if (-not $goExe -or -not (Test-Path -LiteralPath $goExe -PathType Leaf)) { return $null }
    try {
        $versionOutput = & $goExe version 2>$null
        $version = if ($LASTEXITCODE -eq 0) { ($versionOutput -join ' ').Trim() } else { '' }
        return [pscustomobject]@{
            executable_sha256 = Get-FileSha256 $goExe
            version = $version
        }
    } catch {
        return $null
    }
}

# Local Go first; otherwise download a portable toolchain into .tools\go\ (once, then reused)
function Find-GoToolchain {
    $existing = Find-ExistingGoToolchain
    if ($existing) { return $existing }
    Write-Step 'Go is not installed; downloading a portable toolchain (about 80MB)...'
    $zip = Join-Path $env:TEMP 'wb-go-portable.zip'
    Invoke-Curl $GoToolchainUrl $zip
    New-Item -ItemType Directory (Join-Path $repoRoot '.tools') -Force | Out-Null
    Expand-Archive $zip (Join-Path $repoRoot '.tools') -Force
    Remove-Item $zip -Force
    $portable = Join-Path $repoRoot '.tools\go\bin\go.exe'
    if (-not (Test-Path $portable)) { throw 'Portable Go extraction failed' }
    return $portable
}

# ── 2. Upstream source and wb2api.exe ────────────────────────────────
$upstreamDir = Join-Path $repoRoot 'upstream'
$upstreamHashExcludeRegex = @(
    '(^|/)(\.git|__pycache__|auths|data|logs?|tmp)(/|$)',
    '(^|/)(\.env(?:\..*)?|config\.json|users\.json|.*\.db(?:-wal|-shm)?|.*\.log)$',
    '(^|/)wb2api\.exe$'
)
$upstreamPayloadExcludeDirs = @('.git', '__pycache__', 'auths', 'data', 'logs', 'log', 'tmp')
$upstreamPayloadExcludeFiles = @('.env', '.env.*', 'config.json', 'users.json', '*.db', '*.db-wal', '*.db-shm', '*.log')
if (-not $SkipUpstream) {
    # The remote asset digest is the only reliable "is the local source tree current" signal.
    #
    # Checking only for a local go.mod would keep a stale tree forever: the asset and its patches
    # Go version / build script fingerprints all stay the same, so download and compile are
    # both skipped and the exe ships dozens of patches behind.
    $tarPath = Join-Path $env:TEMP 'wb-upstream-src.tar.gz'
    $assetSha = ''
    try {
        Invoke-Curl $UpstreamSrcUrl $tarPath
        $assetSha = Get-FileSha256 $tarPath
    } catch {
        # Offline or flaky network: keep the local source tree instead of failing the build; a
        # clear error follows if there is no tree either.
        Write-Warn2 ('Could not fetch the upstream source package; keeping the local source tree: ' + $_.Exception.Message)
        if (Test-Path -LiteralPath $tarPath) { Remove-Item -LiteralPath $tarPath -Force }
    }
    $upstreamMeta = Read-CacheMeta $upstreamCacheMeta
    $needExtract = -not (Test-Path (Join-Path $upstreamDir 'go.mod'))
    if (-not $needExtract -and $assetSha) {
        $needExtract = ($upstreamMeta.asset_sha256 -ne $assetSha)
    }
    if ($needExtract) {
        if (-not $assetSha) { throw 'No upstream source tree and the source package download failed' }
        Write-Step 'Extracting the upstream source tree...'
        $extractTmp = Join-Path $env:TEMP ('wb-upstream-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory $extractTmp -Force | Out-Null
        try {
            & $TarExe -xzf $tarPath -C $extractTmp
            if ($LASTEXITCODE -ne 0) { throw 'Upstream source extraction failed' }
            New-Item -ItemType Directory $upstreamDir -Force | Out-Null
            # Source only: auths/ holds real account authorizations, data/ is runtime state and
            # config.json holds the api_key. The asset never contains them, but exclude them
            # explicitly so a changed asset layout cannot wipe user data.
            Copy-Tree (Join-Path $extractTmp 'workbuddy2api') $upstreamDir `
                $upstreamPayloadExcludeDirs $upstreamPayloadExcludeFiles
        } finally {
            if (Test-Path -LiteralPath $extractTmp) { Remove-Item -LiteralPath $extractTmp -Recurse -Force }
        }
    } else {
        Write-Step 'Upstream source tree already matches the remote asset; skipping the download'
    }
    if (Test-Path -LiteralPath $tarPath) { Remove-Item -LiteralPath $tarPath -Force }

    $upstreamExe = Join-Path $upstreamDir 'wb2api.exe'
    $upstreamSourceHash = Get-TreeHash $upstreamDir $upstreamHashExcludeRegex
    if (-not $upstreamSourceHash) { throw 'Upstream source fingerprint is empty; build inputs cannot be determined' }
    $goForCache = Find-ExistingGoToolchain
    $goFingerprintForCache = Get-GoToolchainFingerprint $goForCache
    $goFingerprintMatches = if (-not $goForCache) {
        $true
    } else {
        $goFingerprintForCache -and $upstreamMeta -and
            $upstreamMeta.go_executable_sha256 -eq $goFingerprintForCache.executable_sha256 -and
            $upstreamMeta.go_version -eq $goFingerprintForCache.version
    }
    $upstreamArtifactMatches = (Test-Path $upstreamExe) -and $upstreamMeta -and
        $upstreamMeta.artifact_sha256 -eq (Get-FileSha256 $upstreamExe)
    # The asset digest must be part of the cache key: otherwise a replaced remote tarball with an
    # unchanged local tree hits every other fingerprint, the compile is skipped and the exe stays
    # on the old patches. Not checked when the asset could not be fetched (offline).
    $assetMatches = (-not $assetSha) -or
        ($upstreamMeta -and $upstreamMeta.asset_sha256 -eq $assetSha)
    $upstreamCacheValid = (Test-Path $upstreamExe) -and $upstreamMeta -and
        $upstreamMeta.source_sha256 -eq $upstreamSourceHash -and
        $upstreamMeta.source_url -eq $UpstreamSrcUrl -and
        $assetMatches -and
        $upstreamMeta.build_script_sha256 -eq $buildScriptHash -and
        $upstreamMeta.recipe_version -eq $UpstreamBuildRecipeVersion -and
        $goFingerprintMatches -and $upstreamArtifactMatches

    if (-not $upstreamCacheValid) {
        Write-Step 'Upstream source or Go build inputs changed; recompiling wb2api.exe...'
        $goExe = if ($goForCache) { $goForCache } else { Find-GoToolchain }
        $goFingerprint = Get-GoToolchainFingerprint $goExe
        if (-not $goFingerprint) { throw 'Could not fingerprint the Go toolchain' }
        Push-Location $upstreamDir
        try {
            & $goExe build -ldflags '-s -w' -trimpath -o wb2api.exe ./cmd/server
            if ($LASTEXITCODE -ne 0) { throw 'wb2api.exe build failed' }
        } finally { Pop-Location }
        if (-not (Test-Path $upstreamExe)) { throw 'wb2api.exe was not produced by the build' }
        try {
            Write-CacheMeta $upstreamCacheMeta @{
                source_sha256 = $upstreamSourceHash
                source_url = $UpstreamSrcUrl
                asset_sha256 = $assetSha
                build_script_sha256 = $buildScriptHash
                recipe_version = $UpstreamBuildRecipeVersion
                go_executable_sha256 = $goFingerprint.executable_sha256
                go_version = $goFingerprint.version
                artifact_sha256 = Get-FileSha256 $upstreamExe
                cached_at = [DateTime]::UtcNow.ToString('o')
            }
        } catch {
            Write-Warn2 ('Could not write the upstream build cache metadata (build continues): ' + $_.Exception.Message)
        }
    } else {
        Write-Step 'Upstream source, Go toolchain and wb2api.exe fingerprints match; skipping the compile'
    }
}


# ── 3. Python runtime (project cache, then download, then local reuse, then uv fallback)
$runtimeOk = $false
$pyRoot = $null
$uvExeStaged = $null
if (-not $SkipRuntime) {
    $requirementsHash = Get-RequirementsHash
    $runtimeSourceUrl = Resolve-PythonRuntimeUrl

    # Repeat builds of the same project reuse the prepared runtime: no download, no pip install.
    # requirements, Python source or trim recipe changes invalidate the cache.
    if (-not $RefreshRuntime) {
        $cachedRuntime = Find-CachedPythonRuntime $requirementsHash $runtimeSourceUrl $RuntimeBuildRecipeVersion $buildScriptHash
        if ($cachedRuntime) {
            Write-Step ('Reusing the cached project Python runtime: ' + $cachedRuntime)
            $pyRoot = $cachedRuntime
            $runtimeOk = $true
        }
    }

    if (-not $runtimeOk) {
        # 3a. Download python-build-standalone (standard, reproducible path)
        try {
            $sourceUrl = $runtimeSourceUrl
            Write-Step ('Downloading the standalone Python 3.11 runtime (stripped): ' + $sourceUrl)
            $tarPath = Join-Path $env:TEMP 'wb-python-runtime.tar.gz'
            Invoke-Curl $sourceUrl $tarPath
            $pyStage = Join-Path $env:TEMP ('wb-python-' + [Guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory $pyStage -Force | Out-Null
            & $TarExe -xzf $tarPath -C $pyStage
            if ($LASTEXITCODE -ne 0) { throw 'Python runtime extraction failed' }
            Remove-Item $tarPath -Force
            $pyRoot = Join-Path $pyStage 'python'
            if (-not (Test-Path (Join-Path $pyRoot 'python.exe'))) { throw 'Python runtime layout unexpected (python.exe missing)' }
            Prepare-PythonRuntime $pyRoot
            $pyRoot = Save-PythonRuntimeCache $pyRoot $requirementsHash $sourceUrl $RuntimeBuildRecipeVersion $buildScriptHash
            $runtimeOk = $true
        } catch {
            Write-Warn2 $_.Exception.Message
            $pyRoot = $null
        }
    }

    # 3b. Local fallback: reuse a uv-managed Python (offline builds)
    if (-not $runtimeOk) {
        try {
            $localPy = Find-LocalUvPython
            if ($localPy) {
                Write-Step ('Network unavailable; reusing the uv-managed Python on this machine: ' + $localPy)
                $pyStage = Join-Path $env:TEMP ('wb-python-' + [Guid]::NewGuid().ToString('N'))
                New-Item -ItemType Directory $pyStage -Force | Out-Null
                Copy-Tree $localPy (Join-Path $pyStage 'python')
                $pyRoot = Join-Path $pyStage 'python'
                Prepare-PythonRuntime $pyRoot
                $pyRoot = Save-PythonRuntimeCache $pyRoot $requirementsHash ('local:' + $localPy) $RuntimeBuildRecipeVersion $buildScriptHash
                $runtimeOk = $true
            }
        } catch {
            Write-Warn2 $_.Exception.Message
            $pyRoot = $null
        }
    }

    if (-not $runtimeOk) {
        Write-Warn2 'Python runtime could not be bundled; the installer will fall back to uv.exe (first start needs network access to prepare the environment)'
    }
}
if (-not $runtimeOk) {
    # 3c. uv.exe fallback: an installed uv.exe first, a download otherwise
    $uvSource = Find-LocalUv
    if ($uvSource) {
        Write-Step ('Using the uv.exe already on this machine as the runtime fallback tool: ' + $uvSource)
        $uvExeStaged = $uvSource
    } else {
        Write-Step 'Downloading uv.exe (runtime fallback tool)...'
        $uvZip = Join-Path $env:TEMP 'wb-uv.zip'
        Invoke-Curl $UvUrl $uvZip
        $uvTmp = Join-Path $env:TEMP ('wb-uv-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory $uvTmp -Force | Out-Null
        Expand-Archive $uvZip $uvTmp -Force
        Remove-Item $uvZip -Force
        $uvExeStaged = Join-Path $uvTmp 'uv.exe'
        if (-not (Test-Path $uvExeStaged)) { throw 'uv.exe extraction failed' }
    }
}



# ── 4. Assemble the payload staging folder ────────────────────────────────
Write-Step 'Assembling payload...'
New-Item -ItemType Directory $stageDir -Force | Out-Null

Copy-Tree (Join-Path $repoRoot 'server') (Join-Path $stageDir 'server') @('__pycache__') @('*.pyc')
Copy-Tree (Join-Path $repoRoot 'web\out') (Join-Path $stageDir 'web\out')
Copy-Tree (Join-Path $repoRoot 'deploy') (Join-Path $stageDir 'deploy')

# windows\ ships only the runtime scripts (the launcher build tools themselves stay out)
$winScripts = @('start.cmd', 'stop.cmd', 'update.cmd', 'start.ps1', 'stop.ps1', 'update.ps1',
    'service-tools.ps1', 'prepare.ps1', 'python-env.ps1', 'README.md')
$stageWindows = Join-Path $stageDir 'windows'
New-Item -ItemType Directory $stageWindows -Force | Out-Null
foreach ($name in $winScripts) {
    $source = Join-Path (Join-Path $repoRoot 'windows') $name
    if (Test-Path $source) { Copy-Item $source $stageWindows -Force }
}

# User docs whitelist (keep in sync with the docs-pack list in release.yml)
$docsList = @('usage.md', 'features.md', 'screenshots.md', 'development.md', 'security-notes.md',
    'api-tokens.md', 'account-proxy-routes.md', 'SECURITY-AUDIT.md', 'release-signing.md')
$stageDocs = Join-Path $stageDir 'docs'
New-Item -ItemType Directory $stageDocs -Force | Out-Null
foreach ($name in $docsList) {
    $source = Join-Path (Join-Path $repoRoot 'docs') $name
    if (Test-Path $source) { Copy-Item $source $stageDocs -Force }
    else { Write-Warn2 ('User doc missing: docs\' + $name) }
}
if (Test-Path (Join-Path $repoRoot 'docs\images')) {
    Copy-Tree (Join-Path $repoRoot 'docs\images') (Join-Path $stageDocs 'images')
}

foreach ($name in @('.env.example', 'README.md', 'README.zh.md', 'CHANGELOG.md', 'LICENSE',
        'Dockerfile', 'docker-compose.yml')) {
    $source = Join-Path $repoRoot $name
    if (Test-Path $source) { Copy-Item $source $stageDir -Force }
    else { Write-Warn2 ('Root file missing: ' + $name) }
}

# Version marker (read by the web panel and the updater)
$version = (& git describe --tags --always 2>$null)
if (-not $version) { $version = 'dev' }
[System.IO.File]::WriteAllText((Join-Path $stageDir '.version'), $version, (New-Object System.Text.UTF8Encoding($false)))

# Convert the git version to a four-part numeric version Windows accepts:
# v1.0.85-3-gabcdef -> 1.0.85.3; 0.0.0.0 when nothing parses.
function ConvertTo-AssemblyVersion($gitVersion) {
    if ($gitVersion -match '^v?(\d+)\.(\d+)\.(\d+)(?:-(\d+)-g[0-9a-f]+)?') {
        $revision = if ($Matches[4]) { [int]$Matches[4] } else { 0 }
        return ($Matches[1] + '.' + $Matches[2] + '.' + $Matches[3] + '.' + $revision)
    }
    return '0.0.0.0'
}
$assemblyVersion = ConvertTo-AssemblyVersion $version

if (-not $SkipUpstream) {
    Copy-Tree $upstreamDir (Join-Path $stageDir 'upstream') $upstreamPayloadExcludeDirs $upstreamPayloadExcludeFiles
}
if ($runtimeOk) {
    Copy-Tree $pyRoot (Join-Path $stageDir '.runtime\python')
} else {
    $uvDir = Join-Path $stageDir '.tools\uv'
    New-Item -ItemType Directory $uvDir -Force | Out-Null
    Copy-Item $uvExeStaged (Join-Path $uvDir 'uv.exe') -Force
}

# ── 5. Compress the payload ─────────────────────────────────────────
Write-Step 'Compressing payload...'
$zipPath = Join-Path $env:TEMP 'wb-payload.zip'
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem | Out-Null
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stageDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

# ── 6. Compile the installer exe (payload embedded as a resource)────────────────
Write-Step 'Compiling the installer exe (csc)...'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { throw 'csc.exe not found (the compiler that ships with .NET Framework 4.x is required)' }

$iconPath = Join-Path $repoRoot 'web\public\favicon\favicon.ico'
if (-not (Test-Path $iconPath)) { throw 'Icon file missing: web\public\favicon\favicon.ico' }

New-Item -ItemType Directory $distDir -Force | Out-Null
$outExe = Join-Path $distDir 'WorkBuddyManagerSetup.exe'
if (Test-Path $outExe) { Remove-Item $outExe -Force }

# Generated assembly metadata puts the version in the exe's file properties
$assemblyInfoPath = Join-Path $env:TEMP ('wb-assembly-info-' + [Guid]::NewGuid().ToString('N') + '.cs')
$assemblyInfo = @"
using System.Reflection;
[assembly: AssemblyTitle("WorkBuddy Manager")]
[assembly: AssemblyProduct("WorkBuddy Manager")]
[assembly: AssemblyCompany("WorkBuddy Manager")]
[assembly: AssemblyVersion("$assemblyVersion")]
[assembly: AssemblyFileVersion("$assemblyVersion")]
[assembly: AssemblyInformationalVersion("$version")]
"@
[System.IO.File]::WriteAllText($assemblyInfoPath, $assemblyInfo, (New-Object System.Text.UTF8Encoding($false)))

$sourceFiles = @(Get-ChildItem (Join-Path $scriptDir 'src\*.cs') | ForEach-Object { $_.FullName })
if ($sourceFiles.Count -eq 0) { throw 'C# source files not found: windows\launcher\src\*.cs' }
$sources = $sourceFiles + $assemblyInfoPath

& $csc -nologo -target:winexe -codepage:65001 -optimize+ `
    ('-win32icon:' + $iconPath) `
    ('-resource:' + $zipPath + ',payload.zip') `
    ('-out:' + $outExe) `
    -reference:System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll,Microsoft.CSharp.dll `
    $sources
if ($LASTEXITCODE -ne 0) { throw 'csc compile failed' }
Remove-Item $assemblyInfoPath -Force -ErrorAction SilentlyContinue

# ── 7. Report and clean up ───────────────────────────────────────────
$zipMB = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
$exeMB = [math]::Round((Get-Item $outExe).Length / 1MB, 1)
# Same layout as the CI artifact: a `.sha256` beside the installer for verification after download.
# Local builds have no release notes to carry the digest; this file spares the user from computing it.
$exeHash = Get-FileSha256 $outExe
[System.IO.File]::WriteAllText(
    ($outExe + '.sha256'),
    ($exeHash + '  WorkBuddyManagerSetup.exe' + [Environment]::NewLine),
    (New-Object System.Text.ASCIIEncoding))
Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host '==================================' -ForegroundColor Green
Write-Host ' Build complete' -ForegroundColor Green
Write-Host (' Installer: ' + $outExe) -ForegroundColor Green
Write-Host (' Size: ' + $exeMB + ' MB (embedded payload ' + $zipMB + ' MB)') -ForegroundColor Green
Write-Host (' sha256: ' + $exeHash) -ForegroundColor Green
Write-Host (' Checksum file: ' + $outExe + '.sha256') -ForegroundColor Green
if ($runtimeOk) { Write-Host ' Python runtime: bundled (starts after install with no download)' -ForegroundColor Green }
else { Write-Host ' Python runtime: uv.exe fallback (first start needs network access)' -ForegroundColor Yellow }
if (-not $SkipUpstream) { Write-Host ' Upstream gateway: wb2api.exe bundled' -ForegroundColor Green }
Write-Host '==================================' -ForegroundColor Green
