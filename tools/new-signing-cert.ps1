<#
  Creates the certificate GM Hub Server releases are signed with, once.

  A server updates itself by downloading a release and running it. It only does that when the
  download's executable is signed by this exact certificate (the thumbprint is written into
  ServerUpdater.cs), so the certificate is what stops anyone else's build being installed.

  It is self-signed. That does not silence the first-run SmartScreen prompt, but it ties every
  release to one identity and lets a running server tell a real update from a fake one.

  WHERE THE PRIVATE KEY LIVES
  In your Windows certificate store (Current User > Personal), protected by your Windows login.
  There is no password to remember: build-release.ps1 finds the certificate by its thumbprint
  and signs with it. The key never goes in a file in this repository or in a release zip.

  Only the public half (.cer) is written out, and that is safe to hand to anyone.

  BACK IT UP. If this PC is lost, so is the key, and servers already out there will refuse
  every later update. Open certmgr.msc > Personal > Certificates, right-click the certificate >
  All Tasks > Export, choose "Yes, export the private key", set a password, and keep the .pfx
  somewhere safe that is not this repository.

  Usage:
    .\tools\new-signing-cert.ps1            # create it
    .\tools\new-signing-cert.ps1 -Force     # make a second one (running servers will not accept it)
#>
[CmdletBinding()]
param(
  [string]$Subject = 'CN=GM Hub Server, O=RSC Franchise League',
  [string]$OutDir = "$env:LOCALAPPDATA\GMHubServer\signing",
  [int]$YearsValid = 5,
  [switch]$Force
)

$ErrorActionPreference = 'Stop'

$existing = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $Subject -and $_.HasPrivateKey }
if ($existing -and -not $Force) {
  Write-Host 'A signing certificate already exists:' -ForegroundColor Yellow
  $existing | ForEach-Object { Write-Host "  $($_.Thumbprint)  valid until $($_.NotAfter.ToString('d MMM yyyy'))" }
  Write-Host 'Keep using it. Servers only accept updates signed by the one they were built to expect.' -ForegroundColor Yellow
  exit 0
}

New-Item -ItemType Directory -Path $OutDir -Force | Out-Null

# CodeSigningCert is what makes Authenticode accept it; SHA-1 signatures are rejected by
# current Windows. The key is exportable so that it can be backed up.
$cert = New-SelfSignedCertificate `
  -Type CodeSigningCert `
  -Subject $Subject `
  -KeyUsage DigitalSignature `
  -KeyAlgorithm RSA -KeyLength 3072 `
  -HashAlgorithm sha256 `
  -KeyExportPolicy Exportable `
  -CertStoreLocation 'Cert:\CurrentUser\My' `
  -NotAfter (Get-Date).AddYears($YearsValid)

$cer = Join-Path $OutDir 'gmhub-server-codesign.cer'
Export-Certificate -Cert $cert -FilePath $cer | Out-Null

Write-Host ''
Write-Host 'created' -ForegroundColor Green
Write-Host "  private key : in your Windows certificate store (Current User > Personal)"
Write-Host "  public cert : $cer"
Write-Host "  thumbprint  : $($cert.Thumbprint)"
Write-Host "  valid until : $($cert.NotAfter.ToString('d MMM yyyy'))"
Write-Host ''
Write-Host 'Put the thumbprint in src\GMHub.Server\ServerUpdater.cs (ExpectedThumbprint).' -ForegroundColor Yellow
Write-Host 'Then back the certificate up - see the note at the top of this script.' -ForegroundColor Yellow
