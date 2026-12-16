# PocketHub PC

A small Windows app that pairs with **PocketHub Stream** on the handheld. It:

- puts the PC to sleep when the handheld (or UpSnap's Sleep button) asks, and answers before it sleeps,
- reports PC status: Apollo ready or not, and which game is being streamed,
- restarts Apollo when it stops answering,
- sleeps the PC when a stream has ended and nobody has used the PC for a while.

It is a normal Windows app with one window. Minimizing or closing the window sends it to the notification area (bottom right), where it keeps running; right-click the tray icon to quit. When it starts with Windows it opens straight into the tray. Waking the PC stays with UpSnap's Wake-on-LAN, because a sleeping PC can't answer.

It only answers on LAN, link-local and Tailscale addresses, and everything except `/v1/health` needs a token that the handheld gets by pairing.

## Install

1. Download `PocketHubPc-<version>-win-x64.zip` from the latest release (or from the latest run of the **Windows** workflow), and unzip it to a folder that stays, for example `%LOCALAPPDATA%\Programs\PocketHub PC`.
2. Run `PocketHubPc.exe`. The PocketHub PC window opens.
3. Tick **Start with Windows**. Windows asks for permission once. This adds a logon task that starts PocketHub PC as administrator (so it can restart Apollo), in the tray, without asking again, plus a firewall rule for LAN and Tailscale. Then click **Restart as administrator** (or sign out and in).
4. Click **Connect to Apollo**. PocketHub adds its commands to Apollo's *global prep* and *state* commands (keeping yours, with a backup of `sunshine.conf`) and restarts Apollo. From then on Apollo tells PocketHub when a stream starts, pauses, resumes and stops.
5. Choose **Pair a handheld…** and enter the code on the handheld.

If you move the folder, choose **Start with Windows** and **Connect to Apollo** again.

### Replacing SOL (Sleep-On-LAN)

UpSnap's Sleep button calls `http://<PC>:<port>/sleep?format=JSON`. PocketHub can answer that:

1. In the window, tick **Answer UpSnap's Sleep button (replaces SOL)**. It listens on port 8009 with user `upsnap` and a random password (**Copy password**).
2. In UpSnap, edit the PC: Sleep-On-LAN port `8009`, turn on authorization, user `upsnap`, paste the password.
3. Quit `sol.exe` and remove it from startup. Both can't use port 8009 at once.

## The window

| Part | What it shows or does |
| --- | --- |
| Status | Apollo ready or not, what's streaming, when idle sleep will happen, and whether the app runs as administrator. |
| Handhelds | Paired handhelds. **Pair a handheld…** shows a 6-digit code for 5 minutes plus the PC's LAN and Tailscale addresses; **Remove** revokes a token. |
| Sleep after a stream ends | Never, or after 10, 20 (default), 30 or 60 idle minutes. |
| Restart Apollo if it stops answering | On by default. |
| Start with Windows | Logon task, as administrator, opens in the tray, no UAC prompt. |
| Connect to Apollo | Adds the stream start/stop hook to Apollo. |
| Keep awake, Sleep now, Open log | **Keep awake** shows while idle sleep counts down; clicking the "sleeps in a minute" notification does the same. |

The tray icon: left-click opens the window; right-click for Open, Sleep now and Quit.

### Idle sleep

Idle sleep only follows a stream: after Apollo reports the stream paused or stopped, the PC sleeps once both the stream has been over and the keyboard, mouse and controllers have been idle for the chosen time. A PC you use at the desk, without streaming, is never put to sleep. You get a notification a minute before; clicking it keeps the PC awake until after the next stream.

### Apollo watchdog

Every 20 seconds PocketHub reads Apollo's `/serverinfo` on `127.0.0.1:47989`. If the `ApolloService` service is stopped it starts it; if the service runs but Apollo hasn't answered three times in a row, it restarts the service (killing a hung `sunshine.exe` if needed). It waits two minutes after start-up, after waking and after each restart, and makes at most three attempts an hour.

## API (for the handheld)

Base: `http://<PC LAN or Tailscale IP>:47880`. JSON, camelCase. Enum values are snake_case.

| Route | Auth | Answer |
| --- | --- | --- |
| `GET /v1/health` | none | `{"service":"pockethub-pc","version":"0.1.x","ready":true}` |
| `POST /v1/pair` `{"code":"123456","deviceName":"Pocket Max"}` | pairing code | `200 {"token","deviceId","pcName"}`; `409 pairing_closed`; `401 wrong_code` (5 wrong codes close the window) |
| `GET /v1/status` | `Bearer <token>` | See below |
| `POST /v1/sleep` | `Bearer <token>` | `202 {"accepted":true,"delayMs":2000}`, then the PC sleeps |
| `POST /v1/games/launch` `{"uuid","width","height","fps","hdr","replace"}` | `Bearer <token>` | `202 {"accepted":true,"state":"starting"}`; `200 {…,"alreadyRunning":true}` when that game already runs; `409 game_running` (with `running`) when another game runs and `replace` isn't true; `409 apollo_login_missing` / `apollo_login_rejected`; `503 apollo_unreachable`; `502 apollo_refused` with Apollo's message |
| `POST /v1/games/kill` | `Bearer <token>` | `200 {"killed","apolloClosed","process":{"name","pid"}}`; `409 nothing_running`; `502 kill_failed` |

`GET /v1/status`, schema 1 (fields are only ever added):

```json
{
  "schema": 1,
  "service": "pockethub-pc",
  "version": "0.1.12",
  "pcName": "GAMING-PC",
  "power": { "state": "awake", "appUptimeSec": 5230, "userIdleSec": 41 },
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
    "since": "2026-12-15T09:12:03+00:00"
  },
  "autoSleep": { "enabled": true, "idleMinutes": 20, "sleepAt": null },
  "launch": { "state": "ready", "uuid": "<Apollo app UUID>", "name": "Hades", "message": null, "since": "2026-12-15T09:11:40+00:00" },
  "gameProcess": { "name": "Hades", "pid": 18244, "responding": true }
}
```

- `power.state`: `awake`, or `sleeping` once a sleep request is being carried out.
- `apollo.service`: `missing`, `stopped`, `starting`, `running`, `stopping`, `other`.
- `apollo.watchdog.health`: `ok`, `waiting`, `recovering`, `gave_up`, `missing`, `disabled`.
- `stream.active` is false while paused; `stream.game` stays set while the game is paused on the PC, and is null once it was quit.
- `autoSleep.sleepAt` is set while idle sleep is counting down.
- `launch` is the last launch from the handheld, null when there was none in the last two minutes: `starting` until the game's window shows (or 60 s pass), then `ready`; or `failed` with Apollo's `message`.
- `gameProcess` is the process **Force close** ends: the process behind the foreground window since the game started (never a window that was open before it, nor Windows, Playnite, Apollo or a store launcher). `responding` is false while Windows shows it as "Not responding". Null when unknown, and always for Desktop.

### One-tap launch and force close

These need Apollo's web login: click **Apollo web login** in the window and enter the user name and password of Apollo's web page. PocketHub checks them with Apollo and keeps the password encrypted for your Windows user.

- **Launch** asks Apollo itself to start the app (Apollo's `POST /api/apps/launch` on this PC) on a virtual display at the handheld's stream size, so the game is already loading while the handheld connects, and the stream that follows resumes it instead of starting it again. Until a client connects, the game counts as paused, so idle sleep still applies if no stream follows.
- **Force close** ends the game's process and its children, then asks Apollo to close the app (`POST /api/apps/close`) so the next launch starts clean. Either part alone is enough.
- Apollo keeps one web session at a time. Signing in to Apollo's web page in a browser ends PocketHub's session; PocketHub signs in again the next time it needs to, which in turn signs the browser out.

Every route refuses callers outside loopback, 10/8, 172.16/12, 192.168/16, 169.254/16, 100.64/10 (Tailscale), fc00::/7 and fe80::/10, the same rules as the handheld's `PrivateEndpoints`. Plain HTTP is used, like UpSnap; Tailscale encrypts away from home.

## Updates

Updates come through hserver's PocketHub bridge, which reads this repository's releases from GitHub (see the bridge README in pockethub-stream; no token is needed while the repository is public). In the window's **Updates** card, enter the bridge address (`http://100.96.25.125:8092`) and the read token the handheld uses, then **Save and check**. PocketHub PC checks a minute after it starts and then every 12 hours, and tells you when a new version is ready. **Install** downloads `PocketHubPc.exe`, checks its size and SHA-256 against the release's `release.json`, swaps it in next to the old one, and restarts.

Each release carries the zip, `PocketHubPc.exe` and `release.json` (`schemaVersion`, `product`, `version`, `size`, `sha256`). Release by running the **Windows** workflow on `main` with *release* ticked.

## Files

- Settings: `%LOCALAPPDATA%\PocketHub\PC\settings.json` (handheld tokens are stored as SHA-256 hashes only).
- Log: `%LOCALAPPDATA%\PocketHub\PC\pockethub-pc.log`.

## Building

.NET 8 SDK on Windows:

```
dotnet test tests/PocketHub.Pc.Core.Tests
dotnet publish src/PocketHub.Pc.Windows -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o out
```

`PocketHub.Pc.Core` (HTTP API, pairing, watchdog and idle-sleep rules) is plain .NET and its tests run on Linux too. `PocketHub.Pc.Windows` is the window, tray icon and the Windows calls (sleep, idle time, services, scheduled task, firewall). CI builds both on `windows-latest`; run the **Windows** workflow with *release* ticked to publish a GitHub release.
