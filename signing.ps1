# The only certificate read from the key store is the one pinned in this checkout.
$publicPath = Join-Path $PSScriptRoot 'Namao-Publisher.cer'
if (!(Test-Path -LiteralPath $publicPath)) { throw 'Run init-signing.ps1 once on the release PC.' }
$identity = [Security.Cryptography.X509Certificates.X509Certificate2]::new($publicPath)
$thumb = $identity.Thumbprint
$cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$thumb"
if (!$cert.HasPrivateKey -or $cert.NotAfter -lt (Get-Date) -or $cert.NotBefore -gt (Get-Date)) { throw 'A valid signing key is required.' }
$signTool = Get-ChildItem -LiteralPath 'C:\Program Files (x86)\Windows Kits\10\bin' -Directory |
    Where-Object Name -Match '^\d+\.\d+\.\d+\.\d+$' | Sort-Object { [version]$_.Name } -Descending |
    ForEach-Object { Join-Path $_.FullName 'x64\signtool.exe' } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (!$signTool) { throw 'Install signing tools from the Windows SDK.' }
function Set-NamaoSignature([string]$File) {
    & $signTool sign /q /fd SHA256 /s My /sha1 $thumb $File
    if ($LASTEXITCODE -ne 0) { throw "Could not sign $File" }
    $signed = Get-AuthenticodeSignature -LiteralPath $File
    if ($signed.SignerCertificate.Thumbprint -ne $thumb -or $signed.Status -in 'NotSigned','HashMismatch') { throw 'Signer mismatch' }
}
function Write-NamaoSignedData([string]$Data, [string]$Path, [string]$Sidecar) {
    $rsa=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
    try {
        $bytes=[Text.Encoding]::UTF8.GetBytes($Data)
        $sig=$rsa.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        [IO.File]::WriteAllBytes($Path,$bytes)
        [IO.File]::WriteAllBytes($Sidecar,$sig)
    } finally { $rsa.Dispose() }
}
function Protect-NamaoPayload([string]$Dir) {
    foreach ($file in 'Namao.exe','Namao.Bridge.exe','Namao.dll','Namao.Bridge.dll','Rill.Core.dll') {
        Set-NamaoSignature (Join-Path $Dir $file)
    }
    $version=(Get-Item -LiteralPath "$Dir\Namao.exe").VersionInfo.FileVersion
    $lines = @(foreach ($file in (Get-ChildItem -LiteralPath $Dir -Recurse -File | Sort-Object FullName)) {
        (Get-FileHash -LiteralPath $file.FullName).Hash + '  ' + $file.FullName.Substring($Dir.Length+1)
    })
    Write-NamaoSignedData ($version + [char]10 + ($lines -join [char]10)) "$Dir\Namao.files" "$Dir\Namao.sig"
}
