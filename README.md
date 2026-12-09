# GM Hub Server

The shared server behind GM Hub. A GM runs one of these for their franchise; it holds the
franchise's database, reads the league's Google Sheets, and is what the team's browsers and
desktop hubs talk to.

This is a separate repository from GM Hub on purpose: the hub's repository publishes the
releases that update the desktop clients, and the server must not ride along with those.

## Status

**Beta.** Ready to try with a franchise, with rough edges still being smoothed out. What exists:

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
that is **beta** (from v0.1.0; earlier releases were pre-alpha).

Running servers install the latest release by themselves, within the hour. So a release must
always be one they can update to, and update *from* afterwards. Publish with:

```
.\publish-release.ps1 -Notes notes.md
```

It refuses unless all of this holds, and nothing here should be done by hand instead:

- `<Version>` in `GMHub.Server.csproj` is newer than the release already out.
- This repository and the GM Hub repository beside it are committed and pushed, and the tests
  pass. One test, `EveryBuildStillHasItsUpdater`, fails if any part of the updater is removed.
- The build is signed with the server's certificate (`tools\new-signing-cert.ps1`), and the
  finished program, asked with `--self-check`, says its own updater works.
- The release is **not** flagged as a pre-release. GitHub's "latest release" skips those, so
  servers would never see it. "Beta" goes in the title only.

Afterwards it asks GitHub what a server would be told, and fails loudly if that is not the
new version with a zip attached.

`.\build-release.ps1` alone builds the zip without publishing. It prints the GM Hub commit it
compiled against; note that in the release notes, so the build can be repeated.

Never change `ExpectedThumbprint` in `ServerUpdater.cs` or sign with a different certificate:
servers already running accept only the one they were built with.

## The Discord sign-in relay

Discord only sends a login back to an address its application lists. Every server therefore
asks Discord to send people to one fixed page, which passes them on to the server their login
began at:

```
https://andreweprince.github.io/management-hub-server/discord/
```

That page is `relay/discord/index.html`, published with GitHub Pages from the `gh-pages`
branch. It is static, keeps nothing, and cannot finish a login itself: the one-time code
passing through it is useless without a verifier that never leaves the server.

That address is the only one registered on the Discord application besides
`http://localhost:5080/auth/discord/callback`, which a server on its own computer uses
directly. After changing the page, publish it with:

```
git subtree push --prefix relay origin gh-pages
```

Never move or rename the page: its address is built into every released server
(`Discord.Relay`), and those servers would stop being able to sign anyone in.
