# PocketHub PC

A small Windows app that pairs with **PocketHub Stream** on the handheld. It:

- puts the PC to sleep when the handheld (or UpSnap's Sleep button) asks, and answers before it sleeps,
- reports PC status: Apollo ready or not, and which game is being streamed,
- restarts Apollo when it stops answering,
- shows the handheld what Playnite knows: installed games, total playtime, genres, and exactly when a game starts and stops,
- lets the handheld test the speed of its real link to the PC, and tells it whether Tailscale is direct or relayed,
- sleeps the PC when a stream has ended, or it was woken and never used, and nobody has used the PC for a while.

It is a normal Windows app with one window. Minimizing or closing the window sends it to the notification area (bottom right), where it keeps running; right-click the tray icon to quit. When it starts with Windows it opens straight into the tray, and after a boot it already runs without a window [before you sign in](#before-you-sign-in). Waking the PC stays with UpSnap's Wake-on-LAN, because a sleeping PC can't answer.

It only answers on LAN, link-local and Tailscale addresses, and everything except `/v1/health` needs a token that the handheld gets by pairing.

## Install

1. Download `PocketHubPc-<version>-win-x64.zip` from the latest release (or from the latest run of the **Windows** workflow), and unzip it to a folder that stays, for example `%LOCALAPPDATA%\Programs\PocketHub PC`.
2. Run `PocketHubPc.exe`. The PocketHub PC window opens.
3. Tick **Start with Windows**. Windows asks for permission once. This adds a logon task that starts PocketHub PC as administrator (so it can restart Apollo), in the tray, without asking again, a boot task that runs it before you sign in, and a firewall rule for LAN and Tailscale. Then click **Restart as administrator** (or sign out and in).
4. Click **Connect to Apollo**. PocketHub adds its commands to Apollo's *global prep* and *state* commands (keeping yours, with a backup of `sunshine.conf`) and restarts Apollo. From then on Apollo tells PocketHub when a stream starts, pauses, resumes and stops.
5. Click **Pair a handheld** and enter the code on the handheld.
6. Optional, for one-tap launch and force close: click **Add login** in the Apollo card. See [One-tap launch and force close](#one-tap-launch-and-force-close).
7. Optional, with Playnite: click **Add to Playnite**, then restart Playnite. See [Playnite](#playnite).

If you move the folder, choose **Start with Windows** and **Connect to Apollo** again.

### Replacing SOL (Sleep-On-LAN)

UpSnap's Sleep button calls `http://<PC>:<port>/sleep?format=JSON`. PocketHub can answer that:

1. In the window, tick **Answer UpSnap's Sleep button (replaces SOL)**. It listens on port 8009 with user `upsnap` and a random password (**Copy password**).
2. In UpSnap, edit the PC: Sleep-On-LAN port `8009`, turn on authorization, user `upsnap`, paste the password.
3. Quit `sol.exe` and remove it from startup. Both can't use port 8009 at once.

## The window

| Part | What it shows or does |
| --- | --- |
| Top | What the PC is doing, with the game's box art: ready, streaming, a paused game, or what is wrong with Apollo. Below it, when idle sleep will happen. **Sleep now** sleeps the PC; **Keep awake** shows while idle sleep counts down, and clicking the "sleeps in a minute" notification does the same. |
| Handhelds | Paired handhelds. **Pair a handheld** shows a 6-digit code for 5 minutes plus the PC's LAN and Tailscale addresses; **Remove** revokes a token and disconnects that handheld. |
| Sleep | After a stream ends: never, or after 10, 20 (default), 30 or 60 idle minutes. Also **Answer UpSnap's Sleep button**. |
| Apollo | **Connect to Apollo** adds the stream start/stop hook. **Add login** saves [Apollo's web login](#one-tap-launch-and-force-close). **Restart Apollo if it stops answering** is on by default. **Start with Windows** adds a logon task (as administrator, in the tray, no UAC prompt) and a boot task for the time [before you sign in](#before-you-sign-in). |
| Playnite | **Add to Playnite** installs the add-on; afterwards the line says whether Playnite is open and reporting. |
| Updates | hserver's bridge address and read token. Once saved, the card folds into the line at the bottom right. |
| Bottom | Open the log or Apollo's web settings, and export or import the settings. |

The tray icon: left-click opens the window; right-click for Open, Sleep now and Quit. It carries a lime dot while a stream runs and a salmon one when something needs a look: Apollo doesn't answer, PocketHub can't listen, or the PC sleeps within a minute. Starting PocketHub PC again while it runs in the tray opens its window.

### Before you sign in

After a boot, the task **PocketHub PC before sign-in** runs the app without a window or tray icon, as your Windows user and without storing your password. The handheld can see the PC, read the library and put it to sleep, and Apollo is restarted if it hangs. To play, stream the Desktop and sign in; about 10 seconds later the tray app starts and takes over.

- Games can't be launched yet, because Apollo refuses to start programs before someone signs in. The handheld is told to sign in first (`409 sign_in_needed`).
- Pairing needs the window, so it waits until you signed in. So does idle sleep: Windows doesn't say when someone last typed at the sign-in screen.
- It covers a boot, not signing out: after you sign out, the app runs again from the next boot or sign-in.
- An install that already starts with Windows adds this task by itself the first time the new version runs as administrator. Turning off **Start with Windows** removes both tasks.

### Idle sleep

Idle sleep follows a stream: after Apollo reports the stream paused or stopped, the PC sleeps once both the stream has been over and the keyboard, mouse and controllers have been idle for the chosen time. It also follows a wake nobody used: if the PC wakes and there is no stream and no input at all, it sleeps again after the same time. A PC you use at the desk, without streaming, is never put to sleep. You get a notification a minute before; clicking it keeps the PC awake until after the next stream.

Idle sleep waits while a download runs, whichever store or program fetches it: data arriving at 4 Mbps or more, until it has been quiet for 5 minutes. Sleep that you ask for never waits.

### Remembering the stream

The running game is kept in `stream-state.json`, so restarting or updating PocketHub PC mid-game doesn't lose it. Events Apollo sends while the app is closed wait in `missed-apollo-events.jsonl` and are applied when it is back. If the Apollo process that ran the stream is gone (it crashed or was restarted), the stream counts as ended within 20 seconds.

### Apollo watchdog

Every 20 seconds PocketHub reads Apollo's `/serverinfo` on `127.0.0.1:47989`. If the `ApolloService` service is stopped it starts it; if the service runs but Apollo hasn't answered three times in a row, it restarts the service (killing a hung `sunshine.exe` if needed). It waits two minutes after start-up, after waking and after each restart, and makes at most three attempts an hour.

### Playnite

**Add to Playnite** copies a small add-on into Playnite's `Extensions` folder (`%APPDATA%\Playnite`, or next to a portable Playnite); Playnite loads it when it next starts. PocketHub PC keeps it at its own version from then on. To remove it, use Playnite's **Add-ons** window.

The add-on tells PocketHub which games run, start and install, at once and every 30 seconds, and sends each game's playtime, genres, last played date and installed state when they change. It talks only to PocketHub on this PC, with the secret in PocketHub's settings file. With it:

- the handheld shows total playtime, at the desk and streamed, plus genres and installed games. PocketHub keeps the last list, so it shows while Playnite is closed;
- **Force close** ends the process Playnite started (or a window from the game's install folder) instead of whatever window is in front;
- a game quit on the PC stops counting as running. Apollo doesn't notice that by itself, so launching the game again used to resume a stream without it.

Playnite only knows games started through it. For others, and without the add-on, everything works as before.

## API (for the handheld)

Base: `http://<PC LAN or Tailscale IP>:47880`. JSON, camelCase. Enum values are snake_case.

| Route | Auth | Answer |
| --- | --- | --- |
| `GET /v1/health` | none | `{"service":"pockethub-pc","version":"0.1.x","ready":true}` |
| `POST /v1/pair` `{"code":"123456","deviceName":"Pocket Max"}` | pairing code | `200 {"token","deviceId","pcName"}`; `409 pairing_closed`; `401 wrong_code` (5 wrong codes close the window) |
| `DELETE /v1/pair` | `Bearer <token>` | `204`: removes this handheld (the one the token belongs to) from the PC; `401` if it is not paired |
| `GET /v1/status` | `Bearer <token>` | See below |
| `POST /v1/sleep` | `Bearer <token>` | `202 {"accepted":true,"delayMs":2000}`, then the PC sleeps |
| `POST /v1/sleep/cancel` | `Bearer <token>` | `200 {"cancelled":true}` when an idle sleep (`autoSleep.sleepAt`) was coming and is now off until after the next stream; `false` when none was. Never cancels a sleep someone asked for. |
| `GET /v1/library` | `Bearer <token>` | The PC game library, see below. `ETag` is the revision; send it as `If-None-Match` to get `304` when nothing changed |
| `GET /v1/library/covers/{sha256}` | `Bearer <token>` | The box art bytes (`image/png`, `image/jpeg` or `image/webp`, at most 3 MB), cacheable forever; `404` if no game has it |
| `GET /v1/events` | `Bearer <token>` | Server-sent events, see below. `503 too_many_listeners` past 8 at once |
| `GET /v1/speedtest?mb=16` | `Bearer <token>` | 1 to 64 MiB of filler (default 16) for the handheld to time; `400` outside that range. The same contract as the home server's bridge |
| `GET /v1/connection` | `Bearer <token>` | How the caller reaches this PC, see below |
| `POST /v1/games/launch` `{"uuid","width","height","fps","hdr","replace"}` | `Bearer <token>` | `202 {"accepted":true,"state":"starting"}`; `200 {…,"alreadyRunning":true}` when that game already runs; `409 game_running` (with `running`) when another game runs and `replace` isn't true; `409 sign_in_needed` at the Windows sign-in screen; `409 apollo_login_missing` / `apollo_login_rejected`; `503 apollo_unreachable`; `502 apollo_refused` with Apollo's message |
| `POST /v1/games/kill` | `Bearer <token>` | `200 {"killed","apolloClosed","process":{"name","pid"},"message"}`; `message` says what didn't work when only one of the two did, else null; `409 nothing_running`; `502 kill_failed` |

`GET /v1/status`, schema 1 (fields are only ever added):

```json
{
  "schema": 1,
  "service": "pockethub-pc",
  "version": "0.1.12",
  "pcName": "GAMING-PC",
  "power": { "state": "awake", "appUptimeSec": 5230, "userIdleSec": 41, "signedIn": true },
  "apollo": {
    "ready": true,
    "service": "running",
    "version": "7.1.431.-1",
    "hostId": "<Apollo unique id, same as /serverinfo>",
    "watchdog": { "enabled": true, "health": "ok", "lastRestartAt": null, "restartsLastHour": 0 }
  },
  "stream": {
    "active": true,
    "game": { "uuid": "<Apollo app UUID = Playnite game id>", "name": "Hades" },
    "client": "Pocket Max",
    "since": "2026-12-15T09:12:03+00:00",
    "screen": "ready"
  },
  "autoSleep": { "enabled": true, "idleMinutes": 20, "sleepAt": null, "waitingFor": null },
  "library": { "revision": "3f9c0a1b2c3d4e5f", "games": 214, "problem": null },
  "launch": { "state": "ready", "uuid": "<Apollo app UUID>", "name": "Hades", "message": null, "since": "2026-12-15T09:11:40+00:00" },
  "gameProcess": { "name": "Hades", "pid": 18244, "responding": true },
  "playnite": {
    "connected": true, "addonVersion": "1.0", "games": 412,
    "running": [ { "playniteId": "0f6c2f1e-…", "name": "Hades", "since": "2026-12-15T09:12:03+00:00" } ],
    "installing": [ "7a1d4c55-…" ]
  }
}
```

- `power.state`: `awake`, or `sleeping` once a sleep request is being carried out.
- `power.signedIn`: false after a boot until someone signs in to Windows and the tray app takes over. `userIdleSec` is 0 until then.
- `apollo.service`: `missing`, `stopped`, `starting`, `running`, `stopping`, `other`.
- `apollo.watchdog.health`: `ok`, `waiting`, `recovering`, `gave_up`, `missing`, `disabled`.
- `stream.active` is false while paused; `stream.game` stays set while the game is paused on the PC, and is null once it was quit (in Apollo, or on the PC when the Playnite add-on saw it stop).
- `stream.screen` says whether the running game is on screen, so the handheld can keep its loading screen up until then: `starting` until the game's window has filled the screen for 1.5 s, then `ready` until another game starts. A smaller window counts after 10 s (a windowed game, or a launcher that wants an answer), and after 60 s it is `ready` whatever shows. `none` for Desktop or without a game. The `stream` event carries it too.
- `autoSleep.sleepAt` is set while idle sleep is counting down. `autoSleep.waitingFor` is `download` while a download holds it off, else null.
- `playnite.connected` is true while Playnite is open with the add-on. `running` lists every game Playnite runs, streamed or not. `games` is 0 until the add-on has reported once.
- `launch` is the last launch from the handheld, null when there was none in the last two minutes: `starting` until the game's window shows (or 60 s pass), then `ready`; or `failed` with Apollo's `message`.
- `gameProcess` is the process **Force close** ends: the one Playnite reports with the add-on, else the process behind the foreground window since the game started (never a window that was open before it, nor Windows, Playnite, Apollo or a store launcher). `responding` is false while Windows shows it as "Not responding". Null when unknown, and always for Desktop.
- `library.revision` changes whenever `/v1/library` would answer differently.

### Library

`GET /v1/library` serves Apollo's app list straight from its `apps.json` (the file `file_apps` in `sunshine.conf` names, by default `config\apps.json`), which Playnite's Apollo sync fills. The handheld no longer needs to be paired with Apollo, or the PC streaming, to see new games. The file is re-read within 5 seconds of a change, and box art that arrives or changes later is picked up within 30.

```json
{
  "schema": 1,
  "revision": "3f9c0a1b2c3d4e5f",
  "source": "apollo",
  "problem": null,
  "games": [
    { "id": "AAAA…", "name": "Desktop", "uuid": "AAAA…", "playniteId": null, "cover": "<sha256>", "desktop": true },
    { "id": "C5E1…", "name": "Hades", "uuid": "C5E1…", "playniteId": "0f6c2f1e-…", "cover": "<sha256>", "desktop": false,
      "playnite": { "installed": true, "installing": false, "playtimeSec": 45120, "playCount": 31, "lastPlayed": "2026-12-14T21:40:00+00:00",
                    "genres": ["Action", "Roguelike"], "source": "Steam" } },
    { "id": "name:old game", "name": "Old Game", "uuid": null, "playniteId": null, "cover": null, "desktop": false }
  ]
}
```

- `id` is the handheld's cache key: Apollo's app UUID upper-case, else `name:` plus the lower-cased name. Launch and the running game use the same UUID.
- `playniteId` is read from a `playnite://play/<id>` (or `playnite://playnite/start/<id>`) link in the app's command, when there is one.
- `cover` is the SHA-256 of the image file Apollo's `image-path` points to (absolute, or relative to Apollo's `assets` folder). Apollo's `box.png` placeholder counts as no cover. Fetch it from `/v1/library/covers/<cover>`; the same hash always means the same bytes.
- `playnite` is what the Playnite add-on last said about the game; null (as for Desktop above) without the add-on or for a game Playnite doesn't have.
- `problem`: `null`, `apollo_not_found` (no Apollo config folder) or `apps_unreadable` (no `apps.json`). The list is then empty, so keep the one you have. While Playnite is rewriting the file, or for 2 minutes when it is gone, the last good list is kept.
- At most 5,000 games, names at most 200 characters, entries without a name skipped.

### Events

`GET /v1/events` keeps the connection open and sends [server-sent events](https://html.spec.whatwg.org/multipage/server-sent-events.html):

```
retry: 5000
event: hello
data: {…the same object as GET /v1/status…}

event: stream
data: {"active":true,"game":{"uuid":"C5E1…","name":"Hades"},"client":"Pocket Max","since":"2026-12-15T09:12:03+00:00"}

event: library
data: {"revision":"3f9c0a1b2c3d4e5f","games":214}

: ping
```

- `stream` is sent on every Apollo start, pause, resume and stop, and when Playnite saw the game stop; its data is `status.stream`.
- `library` is sent when the revision changes; fetch `/v1/library` then.
- A `: ping` comment comes every 20 seconds. If nothing arrives for about 45 seconds, reconnect. After a reconnect, `hello` brings everything up to date, so no event is lost for good.
- The connection ends when the handheld is removed from the PC; the next request answers `401`.

### Connection check

`GET /v1/connection` says how the handheld that asks is connected to this PC:

```json
{ "schema": 1, "path": "tailscale_relay", "client": "100.101.102.103", "relayRegion": "fra" }
```

| `path` | Meaning |
| --- | --- |
| `lan` | The PC sees a home network address. That includes a handheld that comes in through a Tailscale subnet router at home: Tailscale then ends at the router, and the PC can't see that part. |
| `tailscale_direct` | Tailscale, straight between the two devices. |
| `tailscale_peer_relay` | Tailscale, through another of your devices set up as a peer relay. |
| `tailscale_relay` | Tailscale, through one of its relay servers (`relayRegion`). Usually slower. |
| `tailscale_unknown` | A Tailscale address, but `tailscale status --json` on this PC didn't say how it is connected. |

Tailscale starts every connection relayed and upgrades it to direct when it can, so ask right after a speed test, not before.

### One-tap launch and force close

These need Apollo's web login: click **Add login** in the window's Apollo card and enter the user name and password of Apollo's web page. PocketHub checks them with Apollo and keeps the password encrypted for your Windows user.

- **Launch** asks Apollo itself to start the app (Apollo's `POST /api/apps/launch` on this PC) on a virtual display at the handheld's stream size, so the game is already loading while the handheld connects, and the stream that follows resumes it instead of starting it again. Until a client connects, the game counts as paused, so idle sleep still applies if no stream follows.
- **Force close** ends the game's process and its children, then asks Apollo to close the app (`POST /api/apps/close`) so the next launch starts clean. Either part alone is enough.
- Apollo keeps one web session at a time. Signing in to Apollo's web page in a browser ends PocketHub's session; PocketHub signs in again the next time it needs to, which in turn signs the browser out.

Every route refuses callers outside loopback, 10/8, 172.16/12, 192.168/16, 169.254/16, 100.64/10 (Tailscale), fc00::/7 and fe80::/10, the same rules as the handheld's `PrivateEndpoints`. Plain HTTP is used, like UpSnap; Tailscale encrypts away from home.

## Updates

Updates come through hserver's PocketHub bridge, which reads this repository's releases from GitHub (see the bridge README in pockethub-stream; no token is needed while the repository is public). In the window's **Updates** card, enter the bridge address (`http://100.96.25.125:8092`) and the read token the handheld uses, then **Save and check**. PocketHub PC checks a minute after it starts and then every 12 hours, and tells you when a new version is ready. **Install** downloads `PocketHubPc.exe`, checks its size and SHA-256 against the release's `release.json`, swaps it in next to the old one, and restarts.

Each release carries the zip, `PocketHubPc.exe` and `release.json` (`schemaVersion`, `product`, `version`, `size`, `sha256`). Release by running the **Windows** workflow on `main` with *release* ticked.

## Files

- Settings: `%LOCALAPPDATA%\PocketHub\PC\settings.json` (handheld tokens are stored as SHA-256 hashes only), with a second copy in `settings.json.bak` in case the PC loses power during a save.
- What Playnite last reported: `%LOCALAPPDATA%\PocketHub\PC\playnite-library.json`.
- Stream memory: `stream-state.json` and `missed-apollo-events.jsonl` in the same folder.
- Log: `%LOCALAPPDATA%\PocketHub\PC\pockethub-pc.log`.

## Building

.NET 8 SDK on Windows:

```
dotnet test tests/PocketHub.Pc.Core.Tests
dotnet publish src/PocketHub.Pc.Windows -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o out
```

`PocketHub.Pc.Core` (HTTP API, pairing, watchdog and idle-sleep rules) is plain .NET and its tests run on Linux too. `PocketHub.Pc.Windows` is the window, tray icon and the Windows calls (sleep, idle time, services, scheduled task, firewall). `PocketHub.Playnite` is the Playnite add-on (.NET Framework 4.6.2), embedded in the exe; raise `Version` in its `extension.yaml` and project file when it changes, or installed copies stay as they are. CI builds everything on `windows-latest` and plays a test game in a real Playnite (`tests/playnite`); run the **Windows** workflow with *release* ticked to publish a GitHub release.
