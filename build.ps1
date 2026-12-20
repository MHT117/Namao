param([switch]$PackageOnly, [switch]$Offline)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
. .\signing.ps1
$pin = [Convert]::ToBase64String($identity.RawData)
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot '.dotnet'
$output = Join-Path $PSScriptRoot 'dist\Namao'
New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot 'dist') -Force | Out-Null
$staging = Join-Path $PSScriptRoot ('.test-data\publish-' + [Guid]::NewGuid().ToString('N'))
$target = New-Item -ItemType Directory -Path $staging -Force | Select-Object -ExpandProperty FullName
$restore = @()
if ($Offline) {
    $restore = @("-p:RestoreConfigFile=$PSScriptRoot\NuGet.Offline.config")
    $env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    if (!(Test-Path -LiteralPath '.\.media-cache\nsis-3.13.zip')) { throw 'Offline build requires cached NSIS.' }
}
if (!(Test-Path -LiteralPath '.\.media-cache\media\yt-dlp_win.zip')) {
    if ($Offline) { throw 'Offline build requires the verified media cache.' }
    & .\get-media-tools.ps1
}
foreach ($project in @('Rill', 'Rill.Bridge')) {
    dotnet publish ".\$project\$project.csproj" -c Release --disable-build-servers -r win-x64 --self-contained true -o $target -p:DebugType=None -p:DebugSymbols=false -p:UseSharedCompilation=false "-p:NamaoSigner=$pin" @restore
    if ($LASTEXITCODE -ne 0) { throw "Could not publish $project" }
}
& .\build-browsers.ps1 -ReleaseDirectory $target
foreach ($name in @('README.md','BUILD.md','Namao-Guide.html','SECURITY.md')) { Copy-Item -LiteralPath $name -Destination $target }
Protect-NamaoPayload $target
& .\package.ps1 -Source $target -Offline:$Offline
if (!$PackageOnly) {
    $backup = Join-Path $PSScriptRoot ('.test-data\previous-' + [Guid]::NewGuid().ToString('N'))
    $fresh = Join-Path $PSScriptRoot ('.test-data\ready-' + [Guid]::NewGuid().ToString('N'))
    Copy-Item -LiteralPath $target -Recurse -Destination $fresh
    if (Test-Path -LiteralPath $output) {
        if (!(Test-Path -LiteralPath "$output\Namao.exe") -or (Get-Item -LiteralPath $output).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected destination. Use -PackageOnly.'
        }
        if (Get-Process -Name Namao -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq "$output\Namao.exe" }) { throw 'Exit the running copy before replacing its files.' }
        [IO.Directory]::Move($output, $backup)
    }
    try { [IO.Directory]::Move($fresh, $output) }
    catch {
        if (!(Test-Path -LiteralPath $output) -and (Test-Path -LiteralPath $backup)) { [IO.Directory]::Move($backup, $output) }
        throw
    }
}
