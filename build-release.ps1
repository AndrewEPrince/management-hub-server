<#
  Builds the server's release zip: one self-contained executable plus its page files.

  Self-contained, so a GM does not have to install .NET first.

  The hub's libraries are compiled in from the GM Hub repository beside this one, so the
  build records which hub commit it used. A release is only repeatable if that is known.

  Usage:
    .\build-release.ps1
#>
[CmdletBinding()]
param(
  [string]$OutDir = "artifacts\release",
  [string]$Runtime = "win-x64",
  [string]$Stage = "prealpha"
)

$ErrorActionPreference = 'Stop'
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
