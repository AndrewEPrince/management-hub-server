<#
  Builds the server's release zip: one self-contained executable plus its page files.

  Self-contained, so a GM does not have to install .NET first.

  The hub's libraries are compiled in from the GM Hub repository beside this one, so the
  build records which hub commit it used. A release is only repeatable if that is known.

  The executable is signed with the server's certificate. Running servers update themselves
  from the latest GitHub release and refuse one that is not signed with it.

  Usage:
    .\build-release.ps1
    .\build-release.ps1 -SkipSigning     # a build for yourself, never for a release
#>
[CmdletBinding()]
param(
  [string]$OutDir = "artifacts\release",
  [string]$Runtime = "win-x64",
  [string]$Stage = "prealpha",
  [string]$PfxPath = "$env:LOCALAPPDATA\GMHubServer\signing\gmhub-server-codesign.pfx",
  [string]$CerPath = "$env:LOCALAPPDATA\GMHubServer\signing\gmhub-server-codesign.cer",
  [switch]$SkipSigning
)

$ErrorActionPreference = 'Stop'
# publish-release.ps1 -WhatIf must still build, sign and check for real.
$WhatIfPreference = $false
$stageDir = Join-Path $OutDir 'GM Hub Server'

if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force }
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

Write-Host 'publishing...' -ForegroundColor Cyan
dotnet publish 'src\GMHub.Server\GMHub.Server.csproj' `
  -c Release -r $Runtime --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=none -p:GenerateDocumentationFile=false `
  -o $stageDir --nologo /clp:ErrorsOnly
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }

Get-ChildItem $stageDir -Include *.pdb, *.xml -Recurse | Remove-Item -Force
# Only IIS reads web.config, and this server runs on its own.
Remove-Item (Join-Path $stageDir 'web.config') -Force -ErrorAction SilentlyContinue

Copy-Item 'docs\READ-ME-FIRST.txt' (Join-Path $stageDir 'READ ME FIRST.txt')

# Signed with the server's own certificate (tools\new-signing-cert.ps1). Running servers only
# install an update whose executable carries this signature, so an unsigned build must never
# be published as a release: every server would refuse it.
$exe = Join-Path $stageDir 'GMHub.Server.exe'
if ($SkipSigning) {
  Write-Host 'NOT SIGNED (-SkipSigning). Do not publish this build as a release.' -ForegroundColor Yellow
}
else {
  # The thumbprint the servers are built to expect, read from the source so the two cannot drift.
  $source = Get-Content 'src\GMHub.Server\ServerUpdater.cs' -Raw
  if ($source -notmatch 'ExpectedThumbprint\s*=\s*"([0-9A-Fa-f]{40})"') { throw 'no ExpectedThumbprint in ServerUpdater.cs' }
  $thumbprint = $Matches[1]

  # From the Windows certificate store, where it needs no password. Failing that, from the
  # password-protected file kept beside the public certificate.
  $signCert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Thumbprint -eq $thumbprint -and $_.HasPrivateKey } | Select-Object -First 1
  if (-not $signCert -and (Test-Path $PfxPath)) {
    $pw = if ($env:GMHUB_SERVER_SIGN_PW) { ConvertTo-SecureString $env:GMHUB_SERVER_SIGN_PW -AsPlainText -Force }
          else { Read-Host -AsSecureString "Password for $([IO.Path]::GetFileName($PfxPath))" }
    $signCert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($PfxPath, $pw, 'Exportable,PersistKeySet')
  }
  if (-not $signCert) { throw "no signing certificate $thumbprint - run tools\new-signing-cert.ps1, or pass -SkipSigning for a build you will not release" }
  if ($signCert.Thumbprint -ne $thumbprint) { throw "that certificate is $($signCert.Thumbprint), but servers expect $thumbprint" }

  Write-Host 'signing...' -ForegroundColor Cyan
  # The timestamp keeps a release valid after the certificate itself has expired.
  $sig = Set-AuthenticodeSignature -FilePath $exe -Certificate $signCert -HashAlgorithm SHA256 `
    -TimestampServer 'http://timestamp.digicert.com'
  # UnknownError is what a self-signed certificate reports on a machine that has not been told
  # to trust it. The signature is there and correct.
  if ($sig.Status -ne 'Valid' -and $sig.Status -ne 'UnknownError') { throw "signing failed: $($sig.Status) - $($sig.StatusMessage)" }
  $signedBy = (Get-AuthenticodeSignature $exe).SignerCertificate.Thumbprint
  if ($signedBy -ne $thumbprint) { throw "the executable is signed by $signedBy, not $thumbprint" }
  Write-Host "signed as $($signCert.Subject)  [$thumbprint]" -ForegroundColor Green

  # The public half, for anyone who wants to check a download themselves. Never the .pfx.
  if (Test-Path $CerPath) { Copy-Item $CerPath (Join-Path $stageDir 'GM-Hub-Server-publisher.cer') }

  # EVERY RELEASE MUST BE ABLE TO TAKE THE NEXT ONE. Servers move to this build by themselves;
  # if its updater were missing or broken they would be stranded on it, with no way to send
  # them a fix. So the finished build is asked, and what it serves is looked at, before it is
  # allowed into a zip.
  Write-Host 'checking the updater...' -ForegroundColor Cyan
  $answer = & $exe --self-check
  $answer | ForEach-Object { Write-Host "  $_" }
  if ($LASTEXITCODE -ne 0) { throw 'REFUSING TO PACKAGE: this build could not update itself (see above).' }

  $needed = @(
    @{ File = 'hub\scripts\updates.js';  Has = 'updates.apply';           Why = 'the update notice at the top of the page' },
    @{ File = 'hub\index.html';          Has = 'update-notice';           Why = 'the place the update notice is shown' },
    @{ File = 'wwwroot\hub-bridge.js';   Has = '/api/updates/check';      Why = 'the Check for updates button in Settings' },
    @{ File = 'wwwroot\hub-bridge.js';   Has = 'server.restarting';       Why = 'pages reloading after an update' },
    @{ File = 'wwwroot\hub-bridge.js';   Has = 'updates.progress';        Why = 'the update bar' }
  )
  foreach ($n in $needed) {
    $path = Join-Path $stageDir $n.File
    if (-not (Test-Path $path) -or -not (Select-String -Path $path -SimpleMatch $n.Has -Quiet)) {
      throw "REFUSING TO PACKAGE: $($n.File) is missing $($n.Why)."
    }
  }
  Write-Host 'updater: present and signed' -ForegroundColor Green
}

# A server's data folder holds the franchise's database and its Google key. Neither lives in
# this repository, so neither should ever be here - which is why it is checked: a key in a
# published zip is compromised for good.
$leaked = Get-ChildItem $stageDir -Recurse -Include service-account*.json, *.db, *.pfx, *.p12, *.key `
  -ErrorAction SilentlyContinue
if ($leaked) {
  throw "REFUSING TO PACKAGE: private data is staged for the zip - $($leaked.FullName -join ', ')"
}

$hubRepo = Join-Path $PSScriptRoot '..\GM Hub'
$hubCommit = (git -C $hubRepo rev-parse --short HEAD)
$hubDirty = [bool](git -C $hubRepo status --porcelain)

$zip = Join-Path $OutDir "GM-Hub-Server-$Stage-$Runtime.zip"
Compress-Archive -Path $stageDir -DestinationPath $zip -CompressionLevel Optimal

Write-Host ''
Write-Host "folder : $stageDir" -ForegroundColor Green
Write-Host "zip    : $zip  ($([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB)" -ForegroundColor Green
Write-Host "hub    : $hubCommit" -ForegroundColor Green
if ($hubDirty) {
  Write-Host 'The GM Hub repository has uncommitted changes, so this build cannot be repeated from' -ForegroundColor Yellow
  Write-Host 'that commit alone. Commit the hub first for a build you mean to release.' -ForegroundColor Yellow
}
