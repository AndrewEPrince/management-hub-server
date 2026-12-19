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

- The **scouting page** for everyone on the team: your own list of players, rated 1 to 10 in the GM's criteria with a note, past seasons beside them. The list starts empty and holds the players you add with the search (players in your tiers, found by name), the players the GM or an AGM assigns you, and anyone you have already rated or written about. Sliders with undo on a phone. A scout is sent only their own ratings, and never the rest of the longlist.
- **Assign scout** on every longlist card, for the GM and AGMs: give a player to any of the scouts who cover that player's tier. The card shows who has them, and the player appears on those scouts' pages marked "Assigned to you".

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
branch. It is static, keeps nothing but two short notes in the browser itself, and cannot
finish a login: the one-time code passing through it is useless without a verifier that never
leaves the server.

A login passes through it twice:

- **Out.** `/auth/discord/start` sends the browser to the relay (`?start=1&state=…&code_challenge=…`),
  and the relay sends it on to Discord. The relay builds the Discord link itself, from the
  application id and its own address written into the page; it never takes an address to send
  people to. When the browser arrived from the very server the login names, the relay notes in
  that browser that the login began there.
- **Back.** Discord sends the browser to the relay with `code` and `state`, and the relay passes
  them to `<server>/auth/discord/callback`. The server's address rides in the state, after a dot.

When the note from the way out matches the reply, nobody is asked anything and no page is
shown. The relay stops and asks "You're signing in to `<server>`" only when it cannot see
that the login began at that server in this browser:

- a link somebody made by hand and sent on, which never passed through on the way out. This is
  the case the question is for. Such a link can carry a real server's login but name another
  server to receive the reply, and whoever receives it could finish the login as that person.
  **Do not remove the question** to "just redirect";
- a server older than the one that introduced the way out (v0.0.3 to v0.1.2), the first time
  it is seen in a browser. After one Continue that browser is not asked again;
- a reply that lands in a different browser from the one that began, or a browser that hides
  where it came from.

A server on the person's own computer is never asked about. Discord's own Authorize screen is
asked for every time (`prompt=consent`) and must stay so: it is the one step a made-up link
cannot skip.

That address is the only one registered on the Discord application besides
`http://localhost:5080/auth/discord/callback`, which a server on its own computer uses
directly, with no relay on the way out either.

### Changing and publishing the relay

The way back must keep working for every server already released: the same reading of the
state (http turned to https anywhere but the person's own computer), the same four values
passed on by name (`code`, `state`, `error`, `error_description`), the same
`/auth/discord/callback` path. `AddressAndRelayTests` checks what the page and the server
have in common; the page itself has no automated tests and is walked in a browser.

`git subtree push` publishes committed history only, so commit the page first, then:

```
git subtree push --prefix relay origin gh-pages
```

**Publish the relay before releasing a server that depends on a change to it.** The server
that sends people out by the relay needs the relay that understands `?start=1`: against the
older page, a sign-in would be asked about and then fail with "Discord did not send a login
back". The new page with older servers is fine: they never go out by it, and come back as
they always did. `publish-release.ps1` holds to this order: it downloads the live page and
refuses to publish a server unless it is the same as `relay/discord/index.html` in the commit
being released. GitHub Pages can take ten minutes to serve a new page, so publish the relay
that long before the server.

Never move or rename the page: its address is built into every released server
(`Discord.Relay`), and those servers would stop being able to sign anyone in.
