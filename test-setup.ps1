param([switch]$Offline, [string]$PreviousDirectory)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$dist = Join-Path $PSScriptRoot 'dist'
$setup = Join-Path $dist 'Namao-Setup-x64.exe'
$expected = (Get-Content -LiteralPath "$setup.sha256").Substring(0,64)
if ((Get-FileHash -LiteralPath $setup).Hash -ne $expected) { throw 'Installer digest mismatch' }
$dest = Join-Path $PSScriptRoot ('.test-data\setup-' + [Guid]::NewGuid().ToString('N') + '\Namao')
if (Test-Path -LiteralPath $dest) { throw 'Test path already exists' }
function Invoke-VerifiedSetup([string]$Mode, [string]$Target, [int]$ExpectedCode) {
    # Do not let the installer change between public-key verification and execution.
    $lock = [IO.File]::OpenRead($setup)
    try {
        & .\Verify-Namao.ps1 -ReleaseDirectory $dist
        $run = Start-Process -FilePath $setup -ArgumentList "/S /$Mode /D=$Target" -Wait -PassThru -WindowStyle Hidden
        if ($run.ExitCode -ne $ExpectedCode) { throw "Unexpected $Mode result $($run.ExitCode)" }
    } finally { $lock.Dispose() }
}
Invoke-VerifiedSetup 'EXTRACTONLY' $dest 0
$files = @(Get-Content -LiteralPath (Join-Path $dist 'Namao-files.sha256'))
foreach ($entry in $files) {
    $relative = $entry.Substring(66)
    if ($relative -match '(^\\|\.\.|:)' ) { throw 'Invalid test entry' }
    $fn = Join-Path $dest $relative
    if ((Get-FileHash -LiteralPath $fn).Hash -ne $entry.Substring(0,64)) { throw "Mismatch $relative" }
}
if (!(Test-Path -LiteralPath "$dest\Uninstall.exe") -or @(Get-ChildItem -LiteralPath $dest -File -Recurse).Count -ne $files.Count+1) {throw 'Check file list'}
foreach ($name in @('browser','zen')) {
    $m = Get-Content -LiteralPath "$dest\$name\manifest.json" -Raw | ConvertFrom-Json
    $privacy = if ($name -eq 'zen') { 'spanning' } else { 'not_allowed' }
    if ($m.incognito -ne $privacy) {throw "Unexpected private browsing mode in $name"}
    if (($m.host_permissions -join ',') -ne 'https://www.youtube.com/*' -or $m.content_scripts -or
        ($m.optional_host_permissions -join ',') -ne 'https://*/*' -or
        ($m.permissions -join ',') -ne 'nativeMessaging,contextMenus,activeTab,scripting,storage') {throw 'Unexpected extension permissions'}
}
Write-Output "PASS  $($files.Count) payload hashes, generated uninstaller and both YouTube-only default manifests in $dest"
Get-Item -LiteralPath $setup | Format-List Name,Length
Write-Output "SHA-256 $expected"
$pin = [Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'Namao-Publisher.cer')))
foreach ($file in $setup,"$dest\Namao.exe","$dest\Namao.Bridge.exe","$dest\Rill.Core.dll","$dest\Uninstall.exe") {
    $signed = Get-AuthenticodeSignature -LiteralPath $file
    if ($signed.Status -in 'NotSigned','HashMismatch' -or [Convert]::ToBase64String($signed.SignerCertificate.RawData) -ne $pin) { throw "Wrong signer $file" }
}
Write-Output 'PASS  Authenticode signer matches the project public certificate. Windows trust is separate.'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot '.dotnet'
$restore = @()
if ($Offline) {
    $restore = @("-p:RestoreConfigFile=$PSScriptRoot\NuGet.Offline.config")
    $env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
}
dotnet build .\Rill.Tests\Rill.Tests.csproj -c Release --disable-build-servers "-p:NamaoSigner=$pin" -v:q @restore
if ($LASTEXITCODE) {throw 'Test build failed'}
dotnet .\Rill.Tests\bin\Release\net10.0-windows\Rill.Tests.dll --release $dest $dist
if ($LASTEXITCODE) {throw 'Release security checks failed'}
$candidate = [version](Get-Item -LiteralPath "$dest\Namao.exe").VersionInfo.FileVersion
Invoke-VerifiedSetup 'NAMAOUPDATE' $dest 5
Write-Output 'PASS  Silent reinstall of the same version refused.'
if (!$PreviousDirectory) { return }
$previous = (Resolve-Path -LiteralPath $PreviousDirectory).Path
$fixture = Join-Path (Split-Path -Parent $dest) 'upgrade\Namao'
dotnet .\Rill.Tests\bin\Release\net10.0-windows\Rill.Tests.dll --previous $previous
if ($LASTEXITCODE) {throw 'Invalid previous version'}
New-Item -ItemType Directory -Path $fixture | Out-Null
foreach ($item in 'Namao.exe','Namao.files','Namao.sig') {
    Copy-Item -LiteralPath (Join-Path $previous $item) -Destination $fixture
}
Invoke-VerifiedSetup 'NAMAOUPDATE' $fixture 5
Write-Output 'PASS  Incomplete installation refused.'
$priorFiles = Get-Content -LiteralPath "$previous\Namao.files" | Select-Object -Skip 1
foreach ($entry in $priorFiles) {
    if ($entry -notmatch '^[A-Fa-f0-9]{64}  [A-Za-z0-9_.-]+(\\[A-Za-z0-9_.-]+)*$' -or $entry.Contains('..')) {throw 'Bad inventory path'}
    $item = $entry.Substring(66)
    $out = Join-Path $fixture $item
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $out))
    if ($item -ne 'Namao.exe') { Copy-Item -LiteralPath (Join-Path $previous $item) -Destination $out }
    if ((Get-FileHash -LiteralPath $out).Hash -ne $entry.Substring(0,64)) {throw 'Previous installation changed'}
}
$suffix = $candidate.ToString(3)
$setupLock = [IO.File]::OpenRead($setup)
try {
    & .\Verify-Namao.ps1 -ReleaseDirectory $dist
    $appLock = [IO.File]::OpenRead("$fixture\Namao.exe")
    try {
        $first = Start-Process -FilePath $setup -ArgumentList "/S /NAMAOUPDATE /D=$fixture" -PassThru -WindowStyle Hidden
        $watch = [Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path -LiteralPath "$fixture.incoming-$suffix")) {
            if ($first.HasExited -or $watch.Elapsed.TotalSeconds -gt 20) {throw 'No staging directory created'}
            Start-Sleep -Milliseconds 100
        }
        Invoke-VerifiedSetup 'NAMAOUPDATE' $fixture 4
        if ($first.HasExited) {throw 'Replacement did not wait for the application lock'}
        Write-Output 'PASS  Overlapping installer denied while the first update owns staging.'
    } finally { $appLock.Dispose() }
    if (!$first.WaitForExit(90000) -or $first.ExitCode -ne 0) {throw "Upgrade failed: $($first.ExitCode)"}
} finally { $setupLock.Dispose() }
if (!(Test-Path -LiteralPath "$fixture.previous-$suffix\Namao.exe")) {throw 'Missing update backup'}
dotnet .\Rill.Tests\bin\Release\net10.0-windows\Rill.Tests.dll --previous "$fixture.previous-$suffix"
if ($LASTEXITCODE) {throw 'Backup does not match the signed previous release'}
foreach ($entry in $files) {
    if ((Get-FileHash -LiteralPath (Join-Path $fixture $entry.Substring(66))).Hash -ne $entry.Substring(0,64)) {throw 'Update payload mismatch'}
}
Write-Output 'PASS  Silent replacement and backup in isolated install folder'
