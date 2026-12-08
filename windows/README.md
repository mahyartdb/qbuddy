# Windows scripts

Double-click these scripts or run them from a command line to manage a **native deployment
of WorkBuddy Manager on this machine**. Docker deployments do not use them; see
`docker-compose.yml` in the repository root.

| Script | Purpose |
|---|---|
| `start.cmd` | Starts the panel in the foreground (**closing the window stops it**) and brings up the upstream gateway with it. The first run also generates `.env`, initializes the upstream `config.json` and prepares the Python virtual environment |
| `stop.cmd` | Stops the panel and the upstream gateway |
| `update.cmd` | One-click update: download the release package → **verify its sha256 against the release page (the install is refused when the digest cannot be obtained)** → extract to a temporary folder and verify → replace `server/` and `web/out/` wholesale → sync dependencies |
| `service-tools.ps1` | Background mode: `start` / `stop` / `status` / `restart` (logs go to `data\manager.out.log`) |

```powershell
# Run in the foreground and watch the log (same as double-clicking start.cmd)
.\windows\start.cmd

# Run in the background
powershell -ExecutionPolicy Bypass -File .\windows\service-tools.ps1 start
powershell -ExecutionPolicy Bypass -File .\windows\service-tools.ps1 status
```

**Get the update script itself from the repository.** The release package does not ship this
folder (these scripts serve your native deployment and follow your own paths and habits), and
`update.ps1` backs them up to `.tools\scripts_backup` before an update and restores them here
by name afterwards. In other words, a release package **never** replaces them.

Since v1.0.86 the release package no longer ships a `.sig`, and the `update.ps1` in the
repository switched from "verify the signature" to "verify the sha256". Since 2.2.1 this step
is **fail-closed**: if the release-page digest cannot be obtained, or the digest does not
match the package, the install does not continue. Add `-AllowUnverified` to force it to
continue only when you are sure the package came from the official release page (it prints a
loud warning). So if you use `update.cmd`, **fetch this folder's scripts from the repository
again** (or use the panel's updater under Settings > System update, which runs the
already-updated Python updater): if you stay on the old scripts, versions from v1.0.87 onward
are rejected by the old script itself ("missing the corresponding digital signature file").

**This folder cannot be moved.** The scripts treat the parent of their own folder as the
project root, where they look for `server/`, `web/out`, `.env` and `upstream/`; `update.ps1`
also backs this set of scripts up to `.tools\scripts_backup` before an update and restores
them by name **here** afterwards. Moving the folder elsewhere (or copying a script out on its
own) causes problems such as "start reports .venv not found" or "a second set of scripts
appears in the root after an update".

For the prerequisites and the limits of native mode (upstream update not available, building
`wb2api.exe` by hand, and so on), see
[`deploy/windows-native/README.md`](../deploy/windows-native/README.md) and the
"Windows native deployment" section of [`deploy/README.md`](../deploy/README.md).

## Launcher (installed version)

`launcher/` is an installer + launcher that wraps the scripts above in a graphical interface
and produces a **single-file exe**:

| Artifact | Purpose |
|---|---|
| `build.ps1` | Builds the installer from source: assembles the payload, compiles the upstream `wb2api.exe` (downloads a portable Go toolchain when the machine has no Go), bundles the Python 3.11 runtime and dependencies, compiles with csc |
| `dist\WorkBuddyManagerSetup.exe` | Double-click to open the install wizard: choose a folder to install into, create desktop and Start menu shortcuts, register the uninstall entry under Settings > Apps |
| `dist\WorkBuddyManagerSetup.exe.sha256` | SHA-256 of the installer (same layout as the CI artifact); after distribution, verify it with `certutil -hashfile WorkBuddyManagerSetup.exe SHA256` |
| `WorkBuddyManager.exe` in the install folder | Control window: start / restart / stop the project, run status, change the listen IP and port, open the panel, tick "Start at sign-in (silent, in the tray)", click "Check for Updates" to download and verify the new installer; clicking X lets you choose minimize to tray or exit (and remembers the choice) |
| `Uninstall.exe` in the install folder | Uninstaller: stops the service, removes the shortcuts and registry entries (including the autostart entry), and can keep account and configuration data |

```powershell
# Build the installer (output goes to windows\launcher\dist\)
powershell -ExecutionPolicy Bypass -File windows\launcher\build.ps1
```

The installer embeds the whole runtime environment (Python interpreter and dependencies,
upstream gateway binary, frontend build), so the target machine **does not need Python, Node
or Go installed** and can start right after installing. For build details, see the comments
at the top of [`launcher/build.ps1`](launcher/build.ps1).

### Install folder and uninstalling (two things to know)

**Install folder**: the folder you select in the wizard is treated as the **parent folder**;
the program is installed into its `WorkBuddyManager` subfolder (for example, selecting
`D:\workspace` installs into `D:\workspace\WorkBuddyManager`). Two cases are used as they
are: the selected folder is already this program's install folder (an overwrite install), or
its name is already `WorkBuddyManager`.

**Uninstalling deletes only its own files**: during installation, "which files this program
placed" is written to `WorkBuddyManager.install.txt` in the install folder; uninstalling
deletes only the files listed there and the files inside the program's own folders (`server`,
`web`, `upstream`, `data`, `.runtime` and so on). **Any file that does not belong to this
program is left untouched** and listed on the uninstall completion page. Running the
uninstaller from somewhere that is not an install folder (for example, after copying it
elsewhere) is refused outright, and no file is touched.

### Release assets, third-party sources and security notes

A release runs two jobs in `.github/workflows/release.yml`: Ubuntu builds the `.tar.gz` /
`.zip` release packages, and Windows (the `installer` job) builds and uploads
`WorkBuddyManagerSetup.exe` with its `.sha256`. The build script fetches its own
dependencies, so Go and Python do not need to be preinstalled on the runner.

**This asset is occasionally missing**: when the Windows job fails, it does not appear in the
Release (the release packages themselves are unaffected); in that case, build it once
yourself with the command above. The assets of an already published version are not replaced
by rerunning the workflow: the sha256 in the release notes is a promise to users, and
swapping the bytes would make everyone's update verification fail.

Third-party sources of a default build:

- **Python**: the CPython 3.11 Windows x64 MSVC `install_only_stripped` runtime from
  [Astral python-build-standalone](https://github.com/astral-sh/python-build-standalone). The
  script resolves the newest matching 3.11 package first and falls back to `3.11.17+20261009`
  when that fails; the build log prints the actual download URL. Python's `LICENSE.txt` is
  packaged together with `.runtime\python\`, and the build script refuses to reuse or package
  a bundled runtime that lacks that file.
- **Upstream gateway**: the source is downloaded from the fixed
  [upstream source asset](https://github.com/mahyartdb/qbuddy/releases/download/upstream-src/workbuddy2api-src.tar.gz)
  and compiled with Go from `./cmd/server` into `wb2api.exe`; no prebuilt upstream binary is
  downloaded. `upstream\LICENSE` from the upstream source is distributed with the package.
- **No code signature**: the installer currently has no Authenticode signature, so Windows
  SmartScreen may show a warning such as "Windows protected your PC". This does not mean the
  installer is necessarily malicious; obtain the file only from the project's trusted Releases
  or from a build you made yourself, confirm the source, and then continue past the Windows
  prompt.

With `-SkipRuntime`, or when a default build fails to bundle Python and falls back to uv, the
installer contains only `uv.exe`, and the first start needs network access to prepare the
Python environment; the log at the end of the build states which mode applies.

### Upgrading the installer itself

`update.ps1` inside the app updates only the project code, the frontend and the
dependencies, and protects the local Windows scripts; it **does not update
`WorkBuddyManager.exe` / `Uninstall.exe` themselves**. To upgrade the installer itself:

1. Stop the running WorkBuddy Manager.
2. Download the new `WorkBuddyManagerSetup.exe` from the new version's Release, or rebuild it
   from the source branch.
3. Run the new installer, select the original install folder and confirm the overwrite.
4. An overwrite install keeps `.env`, `data`, `upstream\auths` and `upstream\config.json`;
   the new launcher and uninstaller replace the old versions.

So the installer is not a self-updating program that "fetches the new version by itself"; when
a release has no exe asset, you can only build it yourself first or wait for the maintainers
to upload the Windows installer.
