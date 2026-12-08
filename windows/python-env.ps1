# WorkBuddy Manager - Python interpreter resolution (dot-sourced by the other scripts)
# Bundled runtime (.runtime\python, shipped in the installer) first; uv venv (.venv) as fallback.

# Block user site-packages from overriding the bundled runtime (issue #268): stale packages in the
# user profile (e.g. an old typing_extensions) sort ahead of .runtime and the first-run import check
# dies with ImportError. Every script that dot-sources this file inherits the setting.
$env:PYTHONNOUSERSITE = '1'

function Get-WbPython {
    param([Parameter(Mandatory = $true)][string]$Root)
    foreach ($rel in @('.runtime\python\python.exe', '.venv\Scripts\python.exe')) {
        $path = Join-Path $Root $rel
        if (Test-Path $path) { return $path }
    }
    return $null
}
