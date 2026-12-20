# Project-local, pinned Windows x64 binaries. No system install or PATH changes.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$cache = Join-Path $PSScriptRoot '.media-cache'
$media = Join-Path $cache 'media'
New-Item -ItemType Directory -Force -Path $media | Out-Null
function Get-RillAsset([string]$Url, [string]$Sha256) {
    $dest = Join-Path $cache ([System.IO.Path]::GetFileName($Url))
    if (!(Test-Path -LiteralPath $dest) -or (Get-FileHash -LiteralPath $dest).Hash -ne $Sha256) {
        Invoke-WebRequest -Uri $Url -OutFile $dest -TimeoutSec 400
    }
    if ((Get-FileHash -LiteralPath $dest).Hash -ne $Sha256) { throw "Checksum failed for $dest" }
    Write-Host "Verified $dest"
    return $dest
}

function Expand-RillTool([string]$Archive, [string[]]$Files) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($Archive)
    try {
        foreach ($name in $Files) {
            $items = @($zip.Entries | Where-Object { $_.Name -eq $name })
            if ($items.Count -ne 1) { throw "Expected one $name in $Archive" }
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($items[0], (Join-Path $media $name), $true)
        }
    } finally { $zip.Dispose() }
}

$yt = Get-RillAsset 'https://github.com/yt-dlp/yt-dlp/releases/download/2026.12.12/yt-dlp_win.zip' '838224680e56894d2873fad6441c29a6f52641d96f7ecfd03dd3c799be53a9d7'
Copy-Item -LiteralPath $yt -Destination $media -Force
$deno = Get-RillAsset 'https://github.com/denoland/deno/releases/download/v2.9.9/deno-x86_64-pc-windows-msvc.zip' 'efdeb5d780faba02b4af2dddaaae6b360c188f97f0e43774df56e0240b7aeade'
Expand-RillTool $deno @('deno.exe')
$ff = Get-RillAsset 'https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip' 'b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd'
Expand-RillTool $ff @('ffmpeg.exe', 'ffprobe.exe', 'LICENSE')
Invoke-WebRequest 'https://raw.githubusercontent.com/denoland/deno/v2.9.9/LICENSE.md' -OutFile (Join-Path $media 'DENO-LICENSE.md')
Invoke-WebRequest 'https://raw.githubusercontent.com/yt-dlp/yt-dlp/2026.12.12/LICENSE' -OutFile (Join-Path $media 'YT-DLP-LICENSE.txt')
