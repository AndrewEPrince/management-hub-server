<#
  Publishes a release of the server, and refuses to publish one that running servers could
  not update to - or could not update FROM afterwards.

  Servers install whatever this repository's "latest release" is, by themselves. That makes a
  bad release hard to take back, so every rule that keeps the updater working is checked here
  rather than remembered:

    1. The version is newer than the release already out. An equal or older number is never
       offered to anyone.
    2. The work is committed and pushed, here and in the GM Hub repository it is built from,
       and the tests pass - including the ones that fail if the updater is taken out.
    3. The build is signed with the certificate servers expect, and the finished program says
       its own updater works (build-release.ps1 does both, and refuses otherwise).
    4. The release is NOT flagged as a pre-release. GitHub's "latest release" skips those, so
       servers would never see it. How finished it is goes in the title only.
    5. Afterwards, GitHub is asked the same question a server asks, without signing in, and
       must answer with this version and a zip to download.

  Usage:
    .\publish-release.ps1 -Notes notes.md
    .\publish-release.ps1 -Notes notes.md -WhatIf     # every check, then stop before publishing
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
  [Parameter(Mandatory = $true)][string]$Notes,
  [string]$StageName = 'Pre-alpha',
  [string]$Repo = 'AndrewEPrince/management-hub-server'
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
if (-not (Test-Path $Notes)) { throw "no release notes at $Notes" }

# 1. The version, and that it is newer than what is out.
[xml]$project = Get-Content 'src\GMHub.Server\GMHub.Server.csproj'
$version = [version]($project.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
$tag = "v$version"

$latest = $null
try { $latest = Invoke-RestMethod "https://api.github.com/repos/$Repo/releases/latest" -Headers @{ 'User-Agent' = 'GMHubServer-release' } }
catch { if ($_.Exception.Response.StatusCode.value__ -ne 404) { throw "could not ask GitHub for the latest release: $($_.Exception.Message)" } }
if ($latest) {
  $out = [version]($latest.tag_name.TrimStart('v', 'V'))
  if ($version -le $out) { throw "v$version is not newer than the release already out (v$out). Raise <Version> in GMHub.Server.csproj." }
  Write-Host "v$out is out; publishing v$version" -ForegroundColor Cyan
}

# 2. Committed, pushed, and passing.
foreach ($repoDir in @($PSScriptRoot, (Join-Path $PSScriptRoot '..\GM Hub'))) {
  if (git -C $repoDir status --porcelain) { throw "uncommitted changes in $repoDir - a release is built from a commit." }
  git -C $repoDir fetch --quiet
  if (git -C $repoDir log '@{u}..HEAD' --oneline) { throw "commits in $repoDir are not pushed yet." }
}

Write-Host 'testing...' -ForegroundColor Cyan
dotnet test --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'the tests do not pass.' }

# 3. Built, signed, and its updater checked.
& (Join-Path $PSScriptRoot 'build-release.ps1')
$zip = Get-ChildItem 'artifacts\release\*.zip' | Select-Object -First 1
if (-not $zip) { throw 'the build made no zip.' }

if (-not $PSCmdlet.ShouldProcess("$Repo $tag", 'publish the release')) {
  Write-Host "Every check passed. Stopped before publishing $tag." -ForegroundColor Green
  return
}

# 4. Published as a full release: never --prerelease.
gh release create $tag $zip.FullName --repo $Repo --title "$tag - $StageName" --notes-file $Notes --target main
if ($LASTEXITCODE -ne 0) { throw 'GitHub did not accept the release.' }

# 5. What a server will now be told.
$seen = Invoke-RestMethod "https://api.github.com/repos/$Repo/releases/latest" -Headers @{ 'User-Agent' = 'GMHubServer-release' }
$package = $seen.assets | Where-Object { $_.name -like '*.zip' } | Select-Object -First 1
if ($seen.tag_name -ne $tag -or -not $package) {
  throw "PUBLISHED, BUT SERVERS WILL NOT SEE IT: GitHub's latest release is $($seen.tag_name) with $(@($seen.assets).Count) file(s). Fix the release on GitHub."
}
Write-Host ''
Write-Host "$tag is out. Servers will install it within the hour." -ForegroundColor Green
Write-Host "  $($seen.html_url)"
