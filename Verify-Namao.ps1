param([string]$ReleaseDirectory=(Join-Path $PSScriptRoot 'dist'))
# Use an independently trusted copy of this verifier and fingerprint.
# Reads local data only. It never runs the installer or alters Windows certificate trust.
$ErrorActionPreference='Stop'
$expected='260C92DFB8E7EB30717D718A82171C8C427CCDB8DEDD213CE5E4BCF69E0263D3'
$folder=(Resolve-Path -LiteralPath $ReleaseDirectory).Path
$file=Join-Path $folder 'Namao-Setup-x64.exe'
$auth=Get-AuthenticodeSignature -LiteralPath $file
$cert=$auth.SignerCertificate
if (!$cert -or $auth.Status -in 'HashMismatch','NotSigned' -or
    $cert.GetCertHashString([Security.Cryptography.HashAlgorithmName]::SHA256) -ne $expected) {throw 'The expected signing certificate was not found.'}
if ($cert.NotBefore -gt (Get-Date) -or $cert.NotAfter -lt (Get-Date)) {throw 'Signing certificate outside its validity period.'}
$metadata=Join-Path $folder 'Namao-update.json'
$signature=Join-Path $folder 'Namao-update.sig'
if ((Get-Item -LiteralPath $metadata).Length -gt 16384 -or (Get-Item -LiteralPath $signature).Length -gt 8192) {throw 'Oversized metadata.'}
$bytes=[IO.File]::ReadAllBytes($metadata)
$pub=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($cert)
try {
    if (!$pub.VerifyData($bytes,[IO.File]::ReadAllBytes($signature),[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)) {throw 'Release announcement signature failed.'}
} finally { $pub.Dispose() }
$release=[Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
$setup=Get-Item -LiteralPath $file
if ($release.expires -le [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()) {throw 'Release announcement expired.'}
if ($release.bytes -ne $setup.Length -or $release.sha256 -ne (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash) {throw 'Unexpected installer bytes.'}
Write-Output "PASS  Version $($release.version) signed release metadata and installer match the pinned personal certificate."
Write-Output "SHA-256 $($release.sha256)"
Write-Output "Windows publisher trust is separate. Authenticode status: $($auth.StatusMessage)"
