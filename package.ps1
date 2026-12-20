param([Parameter(Mandatory)][string]$Source, [switch]$Offline)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
. .\signing.ps1
$Source = (Resolve-Path -LiteralPath $Source).Path
if ([IO.Path]::GetDirectoryName($Source) -ne (Join-Path $PSScriptRoot '.test-data') -or
    [IO.Path]::GetFileName($Source) -notmatch '^publish-[a-f0-9]{32}$') { throw 'Use a clean build staging folder.' }
$tools = @{
    'deno.exe' = '0C4AF03C7512CD49FB3133539A75D4DF13359EA4DC60FBF0029C8303EC061B88'
    'ffmpeg.exe' = 'ED8F66CB877087A96F5BBB40A2944F0E764F2AD8870D5CB647360D912E62BC07'
    'ffprobe.exe' = 'DF0199F606FAA88E9AD192732A7C3987ACFB647663534C297772E17730611A08'
    'yt-dlp_win.zip' = '838224680E56894D2873FAD6441C29A6F52641D96F7ECFD03DD3C799BE53A9D7'
}
foreach ($name in $tools.Keys) {
    if ((Get-FileHash -LiteralPath (Join-Path $Source "media\$name")).Hash -ne $tools[$name]) { throw "Unexpected media tool: $name" }
}
$zip = Join-Path $PSScriptRoot '.media-cache\nsis-3.13.zip'
if (!(Test-Path -LiteralPath $zip)) {
    if ($Offline) { throw 'Offline build requires cached NSIS.' }
    Invoke-WebRequest 'https://netix.dl.sourceforge.net/project/nsis/NSIS%203/3.13/nsis-3.13.zip' -OutFile $zip
}
if ((Get-FileHash -LiteralPath $zip).Hash -ne 'BA63DFFC4410EE89193E1CB5A41989991BD77C61068DA17E3156D136B7B0B3D8') {
    throw 'Unexpected NSIS build tools'
}
$toolDir = Join-Path $PSScriptRoot ('.media-cache\compiler-' + [Guid]::NewGuid().ToString('N'))
Expand-Archive -LiteralPath $zip -DestinationPath $toolDir
$compiler = Join-Path $toolDir 'nsis-3.13\makensis.exe'
$install = [Collections.Generic.List[string]]::new()
$uninstall = [Collections.Generic.List[string]]::new()
$cleanup = [Collections.Generic.List[string]]::new()
$checksums = [Collections.Generic.List[string]]::new()
$base = [IO.Path]::GetFileName($Source)
$dirs = @((Get-Item -LiteralPath $Source)) + @(Get-ChildItem -LiteralPath $Source -Recurse -Directory)
foreach ($dir in $dirs) {
    $rel = $dir.FullName.Substring($Source.Length)
    if ($dir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or $rel -notmatch '^(\\[A-Za-z0-9_-]+)*$') { throw 'Invalid folder' }
    $install.Add('SetOutPath "$INSTDIR' + $rel + '"')
    if ($rel) { $cleanup.Insert(0,'RMDir "$INSTDIR' + $rel + '"') }
    foreach ($file in Get-ChildItem -LiteralPath $dir.FullName -File) {
        $path = $rel + '\' + $file.Name
        if ($file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or $file.Name -notmatch '^[a-z0-9_.-]+$' -or
            $file.Name -notmatch '(\.(dll|exe|runtimeconfig.json|deps.json|png|js|css|html|md|txt)|^manifest.json|^LICENSE|^yt-dlp_win\.zip|^Namao\.(files|sig))$' -or
            $file.Name -match 'queue|cookies|history|profile\.json') { throw "Unexpected file $path" }
        $install.Add('File ".test-data\' + $base + $path + '"')
        $uninstall.Add('Delete "$INSTDIR' + $path + '"')
        $checksums.Add((Get-FileHash -LiteralPath $file.FullName).Hash + '  ' + $path.Substring(1))
    }
}
$install.Add('SetOutPath "$INSTDIR"')
$uninstall.AddRange($cleanup)
$install | Set-Content -LiteralPath '.\dist\install-files.nsh' -Encoding Ascii
$uninstall | Set-Content -LiteralPath '.\dist\uninstall-files.nsh' -Encoding Ascii
$checksums | Set-Content -LiteralPath '.\dist\Namao-files.sha256' -Encoding Ascii
$v = [version](Get-Item -LiteralPath "$Source\Namao.exe").VersionInfo.FileVersion
$high = $v.Major * 65536 + $v.Minor
$low = $v.Build * 65536 + $v.Revision
& $compiler /V2 "/DSIGNTOOL=$signTool" "/DTHUMB=$thumb" "/DRELEASE=$($v.ToString(3))" "/DVERSIONHIGH=$high" "/DVERSIONLOW=$low" '.\setup.nsi'
if ($LASTEXITCODE -ne 0) { throw "Setup build failed" }
$setup = 'Namao-Setup-x64.exe'
Set-NamaoSignature (Join-Path $PSScriptRoot "dist\$setup")
$hash = (Get-FileHash -LiteralPath ".\dist\$setup").Hash
$info = Get-Item -LiteralPath ".\dist\$setup"
$release = @{ version = (Get-Item -LiteralPath "$Source\Namao.exe").VersionInfo.FileVersion; bytes = $info.Length; sha256 = $hash; expires = [DateTimeOffset]::UtcNow.AddDays(90).ToUnixTimeSeconds() } | ConvertTo-Json -Compress
Write-NamaoSignedData $release "$PSScriptRoot\dist\Namao-update.json" "$PSScriptRoot\dist\Namao-update.sig"
"$hash  $setup" | Set-Content -LiteralPath ".\dist\$setup.sha256" -Encoding Ascii
Write-Output "$($checksums.Count) files, SHA-256 $hash"
