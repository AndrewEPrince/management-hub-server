# GM Hub Server

The shared server behind GM Hub. A GM runs one of these for their franchise; it holds the
franchise's database, reads the league's Google Sheets, and is what the team's browsers and
desktop hubs talk to.

This is a separate repository from GM Hub on purpose: the hub's repository publishes the
releases that update the desktop clients, and the server must not ride along with those.

## Status

**Pre-alpha.** It is not ready to run a franchise on. What exists:

- The server starts, creates and upgrades its database (backing it up first), and picks a
  free port.
- The first-time **setup wizard** in the browser: home or hosted, tunnel or port forwarding,
  sign in with Discord, the Google key, the sheet links, the franchise, and the first sync.
- The **Sync now** button for the owner.

Not built yet: the tunnel itself, scout links and the Team page, the scout's web page,
linking a desktop hub, shared planning data, and the draft updater.

## Running it

It reuses the hub's libraries, so the GM Hub repository has to sit beside this one:

```
coding/
  GM Hub/
  GM Hub Server/
```

Then:

```
dotnet run --project src/GMHub.Server
```

and open the address it prints (normally http://localhost:5080).

### Discord login

Signing in needs this redirect registered on the GM Hub Discord application, under OAuth2:

```
http://localhost:5080/auth/discord/callback
```

A server on a public address sets `GMHUB_DISCORD_REDIRECT` to the redirect it should use.

### Settings

| Variable | What it does |
| --- | --- |
| `GMHUB_SERVER_DATA` | Folder for the database, Google key and backups. Defaults to `%LOCALAPPDATA%\GMHubServer`. |
| `PORT` | Set by hosting services. The server then listens on every interface at that port. |
| `GMHUB_DISCORD_REDIRECT` | The Discord redirect address, when it is not this server's own. |

## Tests

```
dotnet test
```

## Releases

Releases are on this repository's Releases page, labelled by how finished they are. Right now
that is **pre-alpha**.

To build the zip a release carries:

```
.\build-release.ps1
```

It prints the GM Hub commit it compiled against. Note that in the release, so the build can
be repeated.
