# Builds the Windows installer (Velopack): Setup.exe, portable zip, update packages, and the
# FFmpeg corresponding-source archives (GPL-3.0). Upload everything in artifacts/releases.
#   pwsh build/pack.ps1 [-Version 0.1.0]
# Needs: .NET 11 SDK, `dotnet tool install -g vpk`. Then run build/publish-release.ps1 to put it on the update feed.
param([string]$Version = "0.1.1")
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$publish = Join-Path $root "artifacts\publish"
$out = Join-Path $root "artifacts\releases"

Remove-Item $publish -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish "$root\src\RadioPit.Desktop\RadioPit.Desktop.csproj" -c Release -r win-x64 --self-contained `
    -p:Version=$Version -o $publish
if ($LASTEXITCODE) { throw "publish failed" }

# Trim: native debug symbols (~100 MB) and FFmpeg libraries we never load.
# We only use avformat → avcodec → swresample → avutil (checked: none of them import the others below).
Get-ChildItem $publish -Filter *.pdb | Remove-Item
"avfilter-*.dll", "avdevice-*.dll", "postproc-*.dll", "swscale-*.dll" | ForEach-Object { Get-ChildItem $publish -Filter $_ | Remove-Item }

# --- GPL-3.0 §6: corresponding source for the bundled FFmpeg -----------------------------------
# The shipped DLLs are BtbN FFmpeg-Builds "n7.1-58-g10aaf84f85-20241215" (see THIRD-PARTY-NOTICES.md).
# If the FFmpeg runtime package is ever updated, these pins must change with it — the check below
# stops the build rather than ship binaries next to the wrong source.
$ffmpegCommit  = "10aaf84f855dbcedb8ee2e3fce307e9b98320946"   # FFmpeg, 58 commits after n7.1
$scriptsCommit = "dc38e41621fd62eec41a467dad15462efdb0d516"   # BtbN/FFmpeg-Builds on 2024-12-15

$avcodec = Get-ChildItem $publish -Filter "avcodec-*.dll" | Select-Object -First 1
$dllText = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($avcodec.FullName))
if ($dllText -notmatch "n7\.1-58-g$($ffmpegCommit.Substring(0, 10))") {
    throw "Bundled FFmpeg is not build g$($ffmpegCommit.Substring(0, 10)) - update the source pins in build/pack.ps1 and THIRD-PARTY-NOTICES.md"
}

$cache = Join-Path $root "artifacts\source-cache"
New-Item -ItemType Directory -Force $cache, $out | Out-Null
$sources = @(
    @{ Url = "https://github.com/FFmpeg/FFmpeg/archive/$ffmpegCommit.tar.gz";        File = "ffmpeg-source-n7.1-58-g$($ffmpegCommit.Substring(0, 10)).tar.gz"; Top = "FFmpeg-$ffmpegCommit/" },
    @{ Url = "https://github.com/BtbN/FFmpeg-Builds/archive/$scriptsCommit.tar.gz"; File = "ffmpeg-build-scripts-$($scriptsCommit.Substring(0, 12)).tar.gz";   Top = "FFmpeg-Builds-$scriptsCommit/" }
)
foreach ($s in $sources) {
    $cached = Join-Path $cache $s.File
    if (-not (Test-Path $cached)) {
        Write-Host "Downloading $($s.Url)"
        $ProgressPreference = "SilentlyContinue"
        Invoke-WebRequest -UseBasicParsing $s.Url -OutFile "$cached.part"
        Move-Item "$cached.part" $cached -Force
    }
    # GitHub names the top folder <repo>-<full commit>: proves the archive is the pinned commit.
    $top = & "$env:SystemRoot\System32\tar.exe" -tzf $cached | Select-Object -First 1
    if ($top -ne $s.Top) { Remove-Item $cached; throw "$($s.File): unexpected archive content '$top' (expected '$($s.Top)')" }
    Copy-Item $cached (Join-Path $out $s.File) -Force
}

# Fetch the previous release from the update feed so vpk can build a small delta package against it.
# Fails harmlessly for the very first release (nothing is published yet).
$feed = "https://radiopit.fm/desktop/releases/"
New-Item -ItemType Directory -Force $out | Out-Null
vpk download http --url $feed --outputDir $out
if ($LASTEXITCODE) { Write-Warning "No previous release at $feed - building full packages only."; $global:LASTEXITCODE = 0 }

vpk pack --packId RadioPitDesktop --packVersion $Version --runtime win-x64 --packDir $publish --mainExe RadioPit.exe `
    --packTitle "RadioPit Desktop" --packAuthors "RadioPitDesktop" `
    --icon "$root\src\RadioPit.Desktop\Assets\app.ico" --outputDir $out
if ($LASTEXITCODE) { throw "vpk pack failed" }
Get-ChildItem $out | Select-Object Name, @{n = "MB"; e = { [math]::Round($_.Length / 1MB, 1) } }
