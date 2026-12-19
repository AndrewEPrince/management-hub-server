<#
  Publishes a release of the server, and refuses to publish one that running servers could
  not update to - or could not update FROM afterwards.

  Servers install whatever this repository's "latest release" is, by themselves. That makes a
  bad release hard to take back, so every rule that keeps the updater working is checked here
  rather than remembered:

    1. The version is newer than the release already out. An equal or older number is never
       offered to anyone.
    2. The work is committed and pushed, here and in the GM Hub repository it is built from,
       and the tests pass - including the ones that fail if the updater is taken out. The
       Discord relay page that is live (GitHub Pages) is the one in this commit: servers
       send sign-ins out through it, so it has to be published before they are.
    3. The build is signed with the certificate servers expect, and the finished program says
       its own updater works (build-release.ps1 does both, and refuses otherwise).
    4. The build really updates itself (tools\check-update.ps1): run from its zip in a scratch
       folder, it has to install a newer build of itself, past a program left running where
       the update moves the old one, end its old self and come back on the new one.
    5. The release is NOT flagged as a pre-release. GitHub's "latest release" skips those, so
       servers would never see it. How finished it is goes in the title only.
    6. Afterwards, GitHub is asked the same question a server asks, without signing in, and
       must answer with this version and a zip to download.
    7. The release that was out before is downloaded and run, and has to update itself to
       this one from GitHub, exactly as GMs' servers will.

  Usage:
    .\publish-release.ps1 -Notes notes.md
    .\publish-release.ps1 -Notes notes.md -WhatIf     # every check, then stop before publishing
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
  [Parameter(Mandatory = $true)][string]$Notes,
  [string]$StageName = 'Beta',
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

# 2b. The Discord relay page that is live is the one in this commit. Servers send every sign-in
#     out through it, so a server released ahead of its relay could sign nobody in. The whole
#     page is compared, not a phrase from it: a half-updated page must not pass.
$relayUrl = 'https://andreweprince.github.io/management-hub-server/discord/'
$plain = { param($text) $text.TrimStart([char]0xFEFF).Replace("`r`n", "`n").Replace("`r", "`n").Trim() }
$relayHere = & $plain ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'relay\discord\index.html'), [Text.Encoding]::UTF8))
$web = New-Object Net.WebClient
try {
  $web.Headers['User-Agent'] = 'GMHubServer-release'
  $relayLive = & $plain ([Text.Encoding]::UTF8.GetString($web.DownloadData($relayUrl)))
}
catch { throw "could not read the live Discord relay page at ${relayUrl}: $($_.Exception.Message)" }
finally { $web.Dispose() }
if ($relayLive -cne $relayHere) {
  throw "REFUSING TO PUBLISH: the Discord relay page that is live is not relay\discord\index.html from this commit. Publish it first (git subtree push --prefix relay origin gh-pages), wait ten minutes for GitHub Pages to serve it, then run this again. See 'Changing and publishing the relay' in README.md."
}
Write-Host 'the live Discord relay page matches this commit' -ForegroundColor Cyan

Write-Host 'testing...' -ForegroundColor Cyan
dotnet test --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'the tests do not pass.' }

# 3. Built, signed, and its updater checked.
& (Join-Path $PSScriptRoot 'build-release.ps1')
$zip = Get-ChildItem 'artifacts\release\*.zip' | Select-Object -First 1
if (-not $zip) { throw 'the build made no zip.' }

# 4. It really updates itself.
& (Join-Path $PSScriptRoot 'tools\check-update.ps1') -Package $zip.FullName

if (-not $PSCmdlet.ShouldProcess("$Repo $tag", 'publish the release')) {
  Write-Host "Every check passed. Stopped before publishing $tag." -ForegroundColor Green
  return
}

# 5. Published as a full release: never --prerelease.
gh release create $tag $zip.FullName --repo $Repo --title "$tag - $StageName" --notes-file $Notes --target main
if ($LASTEXITCODE -ne 0) { throw 'GitHub did not accept the release.' }

# 6. What a server will now be told.
$seen = Invoke-RestMethod "https://api.github.com/repos/$Repo/releases/latest" -Headers @{ 'User-Agent' = 'GMHubServer-release' }
$package = $seen.assets | Where-Object { $_.name -like '*.zip' } | Select-Object -First 1
if ($seen.tag_name -ne $tag -or -not $package) {
  throw "PUBLISHED, BUT SERVERS WILL NOT SEE IT: GitHub's latest release is $($seen.tag_name) with $(@($seen.assets).Count) file(s). Fix the release on GitHub."
}
Write-Host ''
Write-Host "$tag is out." -ForegroundColor Green
Write-Host "  $($seen.html_url)"

# 7. A server on the release before installs it from GitHub by itself, as GMs' servers will.
$before = $latest.assets | Where-Object { $_.name -like '*.zip' } | Select-Object -First 1
if ($before) {
  $old = Join-Path ([IO.Path]::GetTempPath()) "gmhub-before-$($latest.tag_name).zip"
  try {
    Invoke-WebRequest $before.browser_download_url -OutFile $old -UseBasicParsing -Headers @{ 'User-Agent' = 'GMHubServer-release' }
    & (Join-Path $PSScriptRoot 'tools\check-update.ps1') -From $old -Expect "$version"
  }
  catch {
    throw "PUBLISHED, BUT A $($latest.tag_name) SERVER DID NOT UPDATE TO IT: $($_.Exception.Message) Servers on $($latest.tag_name) may be stuck - fix it and publish again."
  }
  finally { Remove-Item $old -Force -ErrorAction SilentlyContinue }
}
Write-Host "Servers will install $tag within the hour." -ForegroundColor Green
