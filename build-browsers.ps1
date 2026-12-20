param([string]$ReleaseDirectory = (Join-Path $PSScriptRoot 'dist\Namao'))
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'browser'
$release = $ReleaseDirectory
if (Test-Path -LiteralPath (Join-Path $release 'Namao.sig')) { throw 'Use a test directory or rebuild the entire signed release.' }
$chromeDir = Join-Path $release 'browser'
$zenDir = Join-Path $release 'zen'
$files = @('worker.js','video.js','popup.css','popup.html','popup.js','namao-16.png','namao-32.png','namao-48.png','namao-128.png')
foreach ($dir in @($chromeDir, $zenDir)) {
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    foreach ($file in $files) {
        Copy-Item -LiteralPath (Join-Path $source $file) -Destination $dir -Force
    }
}
$manifestFile = Join-Path $source 'manifest.json'
Copy-Item -LiteralPath $manifestFile -Destination $chromeDir -Force
$manifest = Get-Content -LiteralPath $manifestFile -Raw -Encoding UTF8 | ConvertFrom-Json
$manifest.PSObject.Properties.Remove('key')
# Only Zen can opt into private windows. The user controls the browser switch.
$manifest.incognito = 'spanning'
$manifest.background = @{ scripts = @('worker.js') }
$manifest | Add-Member -NotePropertyName browser_specific_settings -NotePropertyValue @{
    gecko = @{ id = 'rill-downloads@rill.local'; strict_min_version = '140.0' }
}
$json = ConvertTo-Json -InputObject $manifest -Depth 12
[IO.File]::WriteAllText((Join-Path $zenDir 'manifest.json'), $json)

Write-Output "Chrome extension: $chromeDir"
Write-Output "Zen manifest: $zenDir\manifest.json"
