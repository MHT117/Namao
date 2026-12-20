# Run once on the build PC. Only the public certificate belongs in the project.
$ErrorActionPreference='Stop'
$public = Join-Path $PSScriptRoot 'Namao-Publisher.cer'
if (Test-Path -LiteralPath $public) { throw 'An identity already exists. Do not replace a signing key used by existing clients.' }
$cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=Namao Personal Builds' -FriendlyName 'Namao local release signing' -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -Provider 'Microsoft Software Key Storage Provider' -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddYears(3)
[IO.File]::WriteAllBytes($public, $cert.RawData)
Write-Output "Public certificate SHA-256 $((Get-FileHash -LiteralPath $public).Hash)"
