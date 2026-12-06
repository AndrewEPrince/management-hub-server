<#
  Proves a release can update itself, by doing it: a real server is run from the package, in
  a folder of its own with data of its own, and has to install a newer release and come back
  on it. Nothing here touches your own server, its data, or the port it uses.

  Two checks, one for each side of publishing:

  BEFORE publishing (-Package, run by publish-release.ps1, -WhatIf included):
    1. A second build is made with the version one step past this one (0.0.7 -> 0.0.7.1),
       signed the same way, and offered to the new build from a folder on this computer in
       place of GitHub (GMHUB_SERVER_UPDATE_FEED).
    2. The new build is installed in a scratch folder with what stopped servers updating to
       v0.0.5 planted in it: a program still running as GMHub.Server.exe.old.
    3. It has to find the newer build by itself, download it, check its signature, install it,
       restart, end its old self and clear the program it moved aside - within three minutes.
    4. The newer build is then started the way an update starts it, after a server that will
       not stop. It has to end that server and come up.

  AFTER publishing (-From and -Expect, also run by publish-release.ps1):
    The release that was out before is downloaded from GitHub and run. Untouched, it has to
    find the new release on GitHub and update itself to it, exactly as GMs' servers will.

  Usage:
    .\tools\check-update.ps1 -Package artifacts\release\GM-Hub-Server-prealpha-win-x64.zip
    .\tools\check-update.ps1 -From old.zip -Expect 0.0.7
#>
[CmdletBinding(DefaultParameterSetName = 'Package')]
param(
  [Parameter(Mandatory = $true, ParameterSetName = 'Package')][string]$Package,
  [Parameter(Mandatory = $true, ParameterSetName = 'Live')][string]$From,
  [Parameter(Mandatory = $true, ParameterSetName = 'Live')][string]$Expect,
  [Parameter(ParameterSetName = 'Live')][int]$Minutes = 7
)

$ErrorActionPreference = 'Stop'
# publish-release.ps1 -WhatIf must still run every check for real.
$WhatIfPreference = $false
$repo = Split-Path $PSScriptRoot -Parent
$exeName = 'GMHub.Server.exe'
$webServer = $null
$work = Join-Path ([IO.Path]::GetTempPath()) "gmhub-update-check-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
New-Item -ItemType Directory -Path $work -Force | Out-Null

function Say($text, $colour = 'Gray') { Write-Host "  $text" -ForegroundColor $colour }

function Get-FreePort {
  $l = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
  $l.Start(); $port = $l.LocalEndpoint.Port; $l.Stop(); $port
}

# Serves the newer build over the web, the way GitHub does: its address answers with a
# redirect to where the file really is, and the file comes with its size, so the server's own
# download code is what fetches it - the code it will use on GitHub's releases.
function Start-WebServer($folder, $port) {
  $job = Start-Job -ArgumentList $folder, $port -ScriptBlock {
    param($folder, $port)
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $port)
    $listener.Start()
    while ($true) {
      $client = $listener.AcceptTcpClient()
      try {
        $stream = $client.GetStream()
        $reader = [IO.StreamReader]::new($stream, [Text.Encoding]::ASCII, $false, 1024, $true)
        $path = ($reader.ReadLine() -split ' ')[1]
        while ($reader.ReadLine()) { }   # the request's headers, up to the blank line
        $name = [IO.Path]::GetFileName([Uri]::UnescapeDataString($path))
        $file = Join-Path $folder $name
        $send = { param($text) $b = [Text.Encoding]::ASCII.GetBytes($text); $stream.Write($b, 0, $b.Length) }
        if ($path -like '/releases/download/*') {
          & $send "HTTP/1.1 302 Found`r`nLocation: http://127.0.0.1:$port/objects/$name`r`nContent-Length: 0`r`nConnection: close`r`n`r`n"
        }
        elseif ($path -like '/objects/*' -and $name -like '*.zip' -and (Test-Path -LiteralPath $file)) {
          $length = (Get-Item -LiteralPath $file).Length
          & $send "HTTP/1.1 200 OK`r`nContent-Type: application/octet-stream`r`nContent-Length: $length`r`nConnection: close`r`n`r`n"
          $source = [IO.File]::OpenRead($file)
          try { $source.CopyTo($stream) } finally { $source.Dispose() }
        }
        else {
          & $send "HTTP/1.1 404 Not Found`r`nContent-Length: 0`r`nConnection: close`r`n`r`n"
        }
        $stream.Flush()
      }
      catch { }
      finally { $client.Close() }
    }
  }
  # Ready once it answers.
  $until = (Get-Date).AddSeconds(30)
  while ((Get-Date) -lt $until) {
    try { $c = [Net.Sockets.TcpClient]::new('127.0.0.1', $port); $c.Close(); return $job } catch { Start-Sleep -Milliseconds 300 }
  }
  throw "the web server for the newer build did not start: $(Receive-Job $job 2>&1)"
}

# Every process running a program from the scratch folder: the servers, and the planted one.
function Get-Ours {
  Get-Process | Where-Object { try { $_.Path -and $_.Path.StartsWith($work, [StringComparison]::OrdinalIgnoreCase) } catch { $false } }
}

function Get-Status($port) {
  try { Invoke-RestMethod "http://localhost:$port/api/status" -TimeoutSec 3 } catch { $null }
}

function Get-ExeVersion($exe) {
  $v = (Get-Item $exe).VersionInfo
  ($v.ProductVersion -split '\+')[0]
}

# Installs a package as a GM would: unzipped into a folder of its own.
function Install-Package($zip, $name) {
  $to = Join-Path $work $name
  Expand-Archive -Path $zip -DestinationPath $to
  $exe = Get-ChildItem $to -Recurse -Filter $exeName | Select-Object -First 1
  if (-not $exe) { throw "the package $zip has no $exeName" }
  $exe.FullName
}

# A running program in the place an update moves the old one to: Windows will not delete it,
# which is what stopped servers updating to v0.0.5. A copy of ping, kept running.
function Start-Blocker($folder) {
  $at = Join-Path $folder "$exeName.old"
  Copy-Item (Join-Path $env:SystemRoot 'System32\PING.EXE') $at
  $info = [Diagnostics.ProcessStartInfo]::new($at, '-n 900 127.0.0.1')
  $info.UseShellExecute = $false; $info.CreateNoWindow = $true; $info.RedirectStandardOutput = $true
  [Diagnostics.Process]::Start($info)
}

# Starts a server with data of its own, on a free port, answering this computer only. What it
# starts after an update inherits all of this.
function Start-Server($exe, $port, $feed, [string[]]$extra = @()) {
  $saved = @{}
  $set = @{
    GMHUB_SERVER_DATA = (Join-Path $work 'data')
    ASPNETCORE_URLS = "http://localhost:$port"
    PORT = $null
    GMHUB_SERVER_UPDATE_FEED = $feed
  }
  foreach ($k in $set.Keys) { $saved[$k] = [Environment]::GetEnvironmentVariable($k); [Environment]::SetEnvironmentVariable($k, $set[$k]) }
  try {
    # What it prints goes to a log here: that is where it says why an update did not install.
    $log = Join-Path $work "server-$port-$([guid]::NewGuid().ToString('N').Substring(0, 4))"
    $p = @{ FilePath = $exe; WorkingDirectory = (Split-Path $exe); PassThru = $true; NoNewWindow = $true
            RedirectStandardOutput = "$log.log"; RedirectStandardError = "$log.err.log" }
    if ($extra.Count) { $p.ArgumentList = $extra }
    Start-Process @p
  }
  finally {
    foreach ($k in $saved.Keys) { [Environment]::SetEnvironmentVariable($k, $saved[$k]) }
  }
}

# Waits until the server on the port answers as the version wanted, or the time is up.
function Wait-ForVersion($port, $version, $seconds, $what) {
  $until = (Get-Date).AddSeconds($seconds)
  $lastSaid = ''
  while ((Get-Date) -lt $until) {
    $s = Get-Status $port
    $now = if (-not $s) { 'not answering' } elseif ($s.updating) { "v$($s.version), updating: $($s.updating.step)$(if ($null -ne $s.updating.fraction) { " $([math]::Round($s.updating.fraction * 100))%" })" } else { "v$($s.version)" }
    if ($now -ne $lastSaid) { Say $now 'DarkGray'; $lastSaid = $now }
    if ($s.updating.step -eq 'failed') {
      # The reason is only shown to the GM's own pages, so it is read from what the server printed.
      Start-Sleep -Seconds 1
      $why = Get-ChildItem $work -Filter 'server-*.log' | Get-Content |
        Where-Object { $_ -match 'not installed|could not|Could not|failed' } | Select-Object -Last 3
      throw "$what FAILED: $(($why | ForEach-Object { $_.Trim() }) -join ' ')"
    }
    if ($s -and $s.version -eq $version) { return $s }
    Start-Sleep -Seconds 2
  }
  throw "$what FAILED: no server on v$version after $seconds seconds (last seen: $lastSaid). Logs are in $work."
}

function Remove-Work {
  foreach ($p in @(Get-Ours)) { try { $p.Kill(); $p.WaitForExit(10000) | Out-Null } catch { } }
  for ($i = 0; $i -lt 10 -and (Test-Path $work); $i++) {
    try { Remove-Item $work -Recurse -Force -ErrorAction Stop } catch { Start-Sleep -Milliseconds 700 }
  }
}

$ok = $false
try {
  if ($PSCmdlet.ParameterSetName -eq 'Package') {
    $Package = (Resolve-Path $Package).Path
    Write-Host 'checking that this release can update itself...' -ForegroundColor Cyan

    # ---- the newer build to update to: the same code, one step on ----
    $csproj = Join-Path $repo 'src\GMHub.Server\GMHub.Server.csproj'
    $original = [IO.File]::ReadAllText($csproj)
    if ($original -notmatch '<Version>(\d+\.\d+\.\d+)</Version>') { throw 'no three-part <Version> in GMHub.Server.csproj' }
    $version = $Matches[1]
    $probe = "$version.1"
    Say "building v$probe to update to..."
    $probeOut = Join-Path $work 'probe-build'
    Push-Location $repo
    try {
      [IO.File]::WriteAllText($csproj, $original.Replace("<Version>$version</Version>", "<Version>$probe</Version>"))
      & (Join-Path $repo 'build-release.ps1') -OutDir $probeOut *> (Join-Path $work 'probe-build.log')
    }
    finally {
      [IO.File]::WriteAllText($csproj, $original)
      Pop-Location
    }
    $probeZip = Get-ChildItem $probeOut -Filter *.zip | Select-Object -First 1
    if (-not $probeZip) { throw "the v$probe build failed; see $work\probe-build.log" }

    $feed = Join-Path $work 'feed'
    New-Item -ItemType Directory -Path $feed | Out-Null
    Copy-Item $probeZip.FullName $feed
    $webPort = Get-FreePort
    $webServer = Start-WebServer $feed $webPort
    $url = "http://127.0.0.1:$webPort/releases/download/v$probe/$($probeZip.Name)"
    [IO.File]::WriteAllText((Join-Path $feed 'release.json'), (@{ version = $probe; url = $url } | ConvertTo-Json))

    # ---- check 1: the new build finds, installs and restarts into the next one ----
    $exe = Install-Package $Package 'install'
    $folder = Split-Path $exe
    $installed = Get-ExeVersion $exe
    if ($installed -ne $version) { throw "the package is v$installed, but GMHub.Server.csproj says v$version" }
    $blocker = Start-Blocker $folder
    $port = Get-FreePort
    Say "v$version installed, with a program running as $exeName.old; starting it on port $port..."
    $first = Start-Server $exe $port $feed
    Wait-ForVersion $port $probe 180 'UPDATING' | Out-Null

    # Give the new server a moment to finish clearing up after the old one.
    $until = (Get-Date).AddSeconds(45)
    while ((Get-Date) -lt $until -and (-not $first.HasExited -or (Test-Path (Join-Path $folder "$exeName.old")))) { Start-Sleep -Seconds 1 }
    $first.Refresh()
    if (-not $first.HasExited) { throw "UPDATING FAILED: the v$version server (pid $($first.Id)) was still running after the update" }
    if (Test-Path (Join-Path $folder "$exeName.old")) { throw "UPDATING FAILED: $exeName.old was left behind, so the next update would fail" }
    if ((Get-ExeVersion $exe) -ne $probe) { throw "UPDATING FAILED: $exeName is v$(Get-ExeVersion $exe), not v$probe" }
    $servers = @(Get-Ours | Where-Object { $_.Path -ieq $exe })
    if ($servers.Count -ne 1) { throw "UPDATING FAILED: $($servers.Count) servers are running after the update, not one" }
    Say "v$version updated itself to v$probe, past the program in the way, and ended its old self" 'Green'

    # ---- check 2: a server that will not stop is ended by the one replacing it ----
    $servers | ForEach-Object { $_.Kill(); $_.WaitForExit(10000) | Out-Null }
    $port = Get-FreePort
    Say "starting v$probe after a server that will not stop (pid $($blocker.Id))..."
    $null = Start-Server $exe $port $null @('--after-update', "$($blocker.Id)")
    Wait-ForVersion $port $probe 75 'TAKING OVER' | Out-Null
    $blocker.Refresh()
    if (-not $blocker.HasExited) { throw 'TAKING OVER FAILED: the old server was not ended' }
    Say 'it ended the old server and came up' 'Green'
  }
  else {
    # ---- after publishing: the release before updates itself from GitHub ----
    $From = (Resolve-Path $From).Path
    $exe = Install-Package $From 'install'
    $was = Get-ExeVersion $exe
    $port = Get-FreePort
    Write-Host "checking that v$was updates itself to v$Expect from GitHub (up to $Minutes minutes)..." -ForegroundColor Cyan
    $null = Start-Server $exe $port $null
    Wait-ForVersion $port $Expect ($Minutes * 60) "v$was UPDATING FROM GITHUB" | Out-Null
    Say "v$was updated itself to v$Expect from GitHub" 'Green'
  }
  $ok = $true
}
finally {
  if ($webServer) { Stop-Job $webServer -ErrorAction SilentlyContinue; Remove-Job $webServer -Force -ErrorAction SilentlyContinue }
  if ($ok) { Remove-Work } else { Get-Ours | ForEach-Object { try { $_.Kill() } catch { } }; Write-Host "  left for a look: $work" -ForegroundColor Yellow }
}
Write-Host 'update check: passed' -ForegroundColor Green
