# Puts the release built by build/pack.ps1 on the web server that hosts the update feed
# (https://radiopit.fm/desktop/releases/), where installed copies of RadioPit Desktop look for updates.
#   build/publish-release.ps1 [-RemoteHost user@host] [-RemoteDir /path/to/feed/folder] [-WhatIf]
# The server login and folder are not part of the repository: pass them as parameters or set the environment
# variables RADIOPIT_RELEASE_HOST and RADIOPIT_RELEASE_DIR. Needs key-based ssh/scp access to that host.
# Order matters: packages and installers go up first, the feed files (releases.win.json / RELEASES) last, so a client
# never reads a feed that points at a package which isn't there yet.
param(
    [string]$RemoteHost = $env:RADIOPIT_RELEASE_HOST,
    [string]$RemoteDir = $env:RADIOPIT_RELEASE_DIR,
    [switch]$WhatIf
)
$ErrorActionPreference = "Stop"
if (-not $RemoteHost -or -not $RemoteDir) { throw "Set RADIOPIT_RELEASE_HOST (user@host) and RADIOPIT_RELEASE_DIR, or pass -RemoteHost and -RemoteDir." }
# Git Bash rewrites an environment variable such as /var/www/x into C:/Program Files/Git/var/www/x before PowerShell sees it,
# and the upload then lands in a stray folder instead of the feed. Refuse anything that is not a plain absolute Linux path.
if ($RemoteDir -notmatch '^/[^:\\]*$') { throw "RemoteDir '$RemoteDir' is not an absolute Linux path. Set RADIOPIT_RELEASE_DIR from PowerShell, or from Git Bash with MSYS2_ENV_CONV_EXCL=RADIOPIT_RELEASE_DIR." }
$out = Join-Path (Split-Path $PSScriptRoot -Parent) "artifacts\releases"
if (-not (Test-Path (Join-Path $out "releases.win.json"))) { throw "No releases.win.json in $out - run build/pack.ps1 first." }

ssh $RemoteHost "mkdir -p '$RemoteDir'"
if ($LASTEXITCODE) { throw "cannot reach $RemoteHost" }
$remote = @(ssh $RemoteHost "ls -1 '$RemoteDir'")

# Installers keep the same name every release, so they are always replaced; versioned packages and source archives only if missing.
# The FFmpeg corresponding-source archives (GPL-3.0, see THIRD-PARTY-NOTICES.md) go next to the installer too.
$packages = Get-ChildItem $out -File | Where-Object { ($_.Name -like "*.nupkg" -or $_.Name -like "ffmpeg-*.tar.gz") -and $remote -notcontains $_.Name }
$installers = Get-ChildItem $out -File | Where-Object { $_.Name -like "*-Setup.exe" -or $_.Name -like "*-Portable.zip" }
$feed = "assets.win.json", "RELEASES", "releases.win.json" | ForEach-Object { Join-Path $out $_ } | Where-Object { Test-Path $_ }

foreach ($f in @($packages) + @($installers) + @($feed | ForEach-Object { Get-Item $_ })) {
    Write-Host ("upload {0}  ({1} MB)" -f $f.Name, [math]::Round($f.Length / 1MB, 1))
    if ($WhatIf) { continue }
    # Upload under a temporary name and rename, so nobody downloads a half-written file.
    scp -q $f.FullName "${RemoteHost}:$RemoteDir/$($f.Name).part"
    if ($LASTEXITCODE) { throw "upload of $($f.Name) failed" }
    ssh $RemoteHost "mv -f '$RemoteDir/$($f.Name).part' '$RemoteDir/$($f.Name)' && chmod 644 '$RemoteDir/$($f.Name)'"
    if ($LASTEXITCODE) { throw "could not move $($f.Name) into place" }
}
if (-not $WhatIf) {
    # Check that the files really are in the feed folder (an upload to the wrong place still exits 0).
    $now = @(ssh $RemoteHost "ls -1 '$RemoteDir'")
    foreach ($f in @($installers) + @($feed | ForEach-Object { Get-Item $_ })) { if ($now -notcontains $f.Name) { throw "$($f.Name) is not in $RemoteDir after upload" } }
}
if (-not $WhatIf) { Write-Host "Published. Check: curl -I https://radiopit.fm/desktop/releases/releases.win.json" }
