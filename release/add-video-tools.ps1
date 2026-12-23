# Adds yt-dlp and ffmpeg to <package>\tools (full package), in the layout the app expects (Services/VideoToolPaths.cs):
# tools\yt-dlp\yt-dlp.exe and tools\ffmpeg\ffmpeg.exe. Both are the latest official builds at publish time: the app keeps
# yt-dlp up to date itself, and the ffmpeg builds only exist as a rolling "latest" release, so nothing is pinned here.
# Every download is checked against the SHA-256 published next to it. Licenses and source links go to tools\THIRD-PARTY-NOTICES.txt.
param(
    [Parameter(Mandatory = $true)]
    [string]$PackageDirectory,

    # Local default: dist/.cache/video-tools (git-ignored; keeps the ~110 MB download off the system drive). CI passes RUNNER_TEMP.
    [string]$CacheDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) "dist\.cache\video-tools")
)

$ErrorActionPreference = "Stop"
# The progress bar slows large downloads in Windows PowerShell by an order of magnitude.
$ProgressPreference = "SilentlyContinue"
Add-Type -AssemblyName System.IO.Compression.FileSystem

$ytDlpReleases = "https://github.com/yt-dlp/yt-dlp-nightly-builds/releases"
$ffmpegRelease = "https://github.com/yt-dlp/FFmpeg-Builds/releases/download/latest"
$ffmpegArchive = "ffmpeg-master-latest-win64-gpl-shared.zip"

New-Item -ItemType Directory -Force -Path $CacheDirectory | Out-Null
$packageRoot = (Resolve-Path -LiteralPath $PackageDirectory).Path
$destination = Join-Path $packageRoot "tools"
if (Test-Path -LiteralPath $destination) {
    Remove-Item -LiteralPath $destination -Recurse -Force
}

# Downloads <BaseUrl>/<FileName> (or reuses the cached copy) and returns its path once the published SHA-256 matches.
function Get-VerifiedArchive([string]$BaseUrl, [string]$FileName, [string]$ChecksumFile) {
    for ($attempt = 1; ; $attempt++) {
        $checksums = [string](Invoke-RestMethod -Uri "$BaseUrl/$ChecksumFile" -UseBasicParsing)
        $line = $checksums -split "`n" | Where-Object { $_.Trim() -match "^[0-9a-fA-F]{64}\s+\*?$([regex]::Escape($FileName))$" } | Select-Object -First 1
        if (-not $line) {
            throw "No checksum for $FileName in $BaseUrl/$ChecksumFile"
        }

        $expected = $line.Trim().Substring(0, 64).ToLowerInvariant()
        $path = Join-Path $CacheDirectory "$expected.zip"
        if (-not (Test-Path -LiteralPath $path)) {
            Write-Host "Downloading $BaseUrl/$FileName"
            Invoke-WebRequest -Uri "$BaseUrl/$FileName" -OutFile "$path.partial" -UseBasicParsing
            Move-Item -LiteralPath "$path.partial" -Destination $path -Force
        }

        $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -eq $expected) {
            return $path
        }

        Remove-Item -LiteralPath $path -Force
        # The rolling ffmpeg release may be replaced between the two requests; try once more before giving up.
        if ($attempt -eq 2) {
            throw "SHA-256 mismatch for ${FileName}: expected '$expected', got '$actual'."
        }
    }
}

# releases/latest redirects to releases/tag/<version>. HttpWebRequest exposes the final address the same way in Windows PowerShell and PowerShell 7.
$request = [System.Net.WebRequest]::Create("$ytDlpReleases/latest")
$request.Method = "HEAD"
$response = $request.GetResponse()
$ytDlpVersion = $response.ResponseUri.Segments[-1].Trim('/')
$response.Close()
if ($ytDlpVersion -notmatch '^\d{4}\.\d{2}\.\d{2}(\.\d+)?$') {
    throw "Unexpected yt-dlp version '$ytDlpVersion'."
}

$ytDlpZip = Get-VerifiedArchive "$ytDlpReleases/download/$ytDlpVersion" "yt-dlp_win.zip" "SHA2-256SUMS"
$ytDlpFolder = Join-Path $destination "yt-dlp"
New-Item -ItemType Directory -Force -Path $ytDlpFolder | Out-Null
[System.IO.Compression.ZipFile]::ExtractToDirectory($ytDlpZip, $ytDlpFolder)

$ffmpegZip = Get-VerifiedArchive $ffmpegRelease $ffmpegArchive "checksums.sha256"
$ffmpegFolder = Join-Path $destination "ffmpeg"
New-Item -ItemType Directory -Force -Path $ffmpegFolder | Out-Null
$archive = [System.IO.Compression.ZipFile]::OpenRead($ffmpegZip)
try {
    # Same selection as VideoToolInstaller.KeepFfmpegFile: programs, their libraries and the license; no ffplay, headers or docs.
    foreach ($entry in $archive.Entries) {
        $isNeeded = $entry.Name -like "*.dll" -or $entry.Name -in @("ffmpeg.exe", "ffprobe.exe", "LICENSE.txt")
        if ($isNeeded) {
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $ffmpegFolder $entry.Name), $true)
        }
    }
} finally {
    $archive.Dispose()
}

$ffmpegVersion = ((& (Join-Path $ffmpegFolder "ffmpeg.exe") -version | Select-Object -First 1) -split ' ')[2]
$notices = @"
This folder contains two separate programs that Genshin Browser starts to download videos. They are not part of
Genshin Browser and keep their own licenses. Deleting this folder only disables the bundled copies.

yt-dlp $ytDlpVersion (tools\yt-dlp)
  Unmodified official build: $ytDlpReleases/tag/$ytDlpVersion
  Source code: https://github.com/yt-dlp/yt-dlp
  License: the source code is in the public domain (The Unlicense); this Windows build also contains components under
  other licenses and is distributed under the GNU General Public License v3 or later.
  Component licenses: yt-dlp\_internal\THIRD_PARTY_LICENSES.txt

FFmpeg $ffmpegVersion (tools\ffmpeg)
  Unmodified official yt-dlp build: https://github.com/yt-dlp/FFmpeg-Builds
  Source code: https://git.ffmpeg.org/ffmpeg.git and https://github.com/yt-dlp/FFmpeg-Builds (build scripts and libraries)
  License: GNU General Public License v3, full text in ffmpeg\LICENSE.txt (it also applies to the yt-dlp build above).
"@
[System.IO.File]::WriteAllText(
    (Join-Path $destination "THIRD-PARTY-NOTICES.txt"),
    ($notices -replace "`r?`n", "`r`n"),
    [System.Text.UTF8Encoding]::new($false))

$files = @(Get-ChildItem -LiteralPath $destination -Recurse -File)
$totalMiB = [math]::Round((($files | Measure-Object Length -Sum).Sum / 1MB), 2)
Write-Host "Added yt-dlp $ytDlpVersion and ffmpeg $ffmpegVersion to ${destination}: $($files.Count) files, $totalMiB MiB."
