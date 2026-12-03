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
- The **Team page** for the GM and AGMs: single-use scout links that run out after 48 hours, accepting or declining people who use one, making someone an AGM or a scout, removing them, and choosing which tiers each scout covers.
- **View as** for the GM: see the server as an AGM or a scout does, held to the same limits by the server.
- **Sync now** for the GM and AGMs.

- The **scouting page** for everyone on the team: the longlist players in your tiers, rated 1 to 10 in five categories with a note, past seasons beside them, and a search to add players in your tiers. Sliders with undo on a phone. A scout is sent only their own ratings.

- **The hub in a browser** for the GM and AGMs, under `/hub/`: the desktop app's own screens (Roster Planner, Longlist, Trade, Players, Season, Tryouts, Draft, Invites, Settings), served by the server and answered by the hub's own code from the GM Hub repository. Closed to scouts.

Not built yet: the tunnel itself,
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
