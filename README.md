# PocketHub PC

A small Windows tray app that pairs with **PocketHub Stream** on the handheld. It:

- puts the PC to sleep when the handheld (or UpSnap's Sleep button) asks, and answers before it sleeps,
- reports PC status: Apollo ready or not, and which game is being streamed,
- restarts Apollo when it stops answering,
- sleeps the PC when a stream has ended and nobody has used the PC for a while.

There is no window: just an icon in the notification area (bottom right). Waking the PC stays with UpSnap's Wake-on-LAN, because a sleeping PC can't answer.

It only answers on LAN, link-local and Tailscale addresses, and everything except `/v1/health` needs a token that the handheld gets by pairing.

## Install

1. Download `PocketHubPc-<version>-win-x64.zip` from the latest release (or from the latest run of the **Windows** workflow), and unzip it to a folder that stays, for example `%LOCALAPPDATA%\Programs\PocketHub PC`.
2. Run `PocketHubPc.exe`. The PocketHub icon appears in the tray.
3. Right-click it and choose **Start with Windows**. Windows asks for permission once. This adds a logon task that starts PocketHub PC elevated (so it can restart Apollo) without asking again, and a firewall rule for LAN and Tailscale.
4. Choose **Connect to Apollo…**. PocketHub adds its commands to Apollo's *global prep* and *state* commands (keeping yours, with a backup of `sunshine.conf`) and restarts Apollo. From then on Apollo tells PocketHub when a stream starts, pauses, resumes and stops.
5. Choose **Pair a handheld…** and enter the code on the handheld.

If you move the folder, choose **Start with Windows** and **Connect to Apollo** again.

### Replacing SOL (Sleep-On-LAN)

UpSnap's Sleep button calls `http://<PC>:<port>/sleep?format=JSON`. PocketHub can answer that:

1. In the tray menu, open **UpSnap Sleep button (replaces SOL)** and turn it **On**. It listens on port 8009 with user `upsnap` and a random password (**Copy password**).
2. In UpSnap, edit the PC: Sleep-On-LAN port `8009`, turn on authorization, user `upsnap`, paste the password.
3. Quit `sol.exe` and remove it from startup. Both can't use port 8009 at once.

## Tray menu

| Item | What it does |
| --- | --- |
| Status line | Apollo ready or not, and what's streaming. Left-click the icon for the same. |
| Pair a handheld… | Shows a 6-digit code for 5 minutes, plus the PC's LAN and Tailscale addresses. |
| Paired handhelds | Lists paired handhelds; remove one to revoke its token. |
| Sleep after a stream ends | Never, or after 10, 20 (default), 30 or 60 idle minutes. |
| Keep awake | Shown while idle sleep is counting down. Also: click the "sleeps in a minute" notification. |
| Restart Apollo if it stops answering | On by default. |
| Start with Windows | Logon task, elevated, no UAC prompt. |
| Sleep now, Open log, Quit | |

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
  "autoSleep": { "enabled": true, "idleMinutes": 20, "sleepAt": null }
}
```

- `power.state`: `awake`, or `sleeping` once a sleep request is being carried out.
- `apollo.service`: `missing`, `stopped`, `starting`, `running`, `stopping`, `other`.
- `apollo.watchdog.health`: `ok`, `waiting`, `recovering`, `gave_up`, `missing`, `disabled`.
- `stream.active` is false while paused; `stream.game` stays set while the game is paused on the PC, and is null once it was quit.
- `autoSleep.sleepAt` is set while idle sleep is counting down.

Every route refuses callers outside loopback, 10/8, 172.16/12, 192.168/16, 169.254/16, 100.64/10 (Tailscale), fc00::/7 and fe80::/10, the same rules as the handheld's `PrivateEndpoints`. Plain HTTP is used, like UpSnap; Tailscale encrypts away from home.

## Files

- Settings: `%LOCALAPPDATA%\PocketHub\PC\settings.json` (handheld tokens are stored as SHA-256 hashes only).
- Log: `%LOCALAPPDATA%\PocketHub\PC\pockethub-pc.log`.

## Building

.NET 8 SDK on Windows:

```
dotnet test tests/PocketHub.Pc.Core.Tests
dotnet publish src/PocketHub.Pc.Windows -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o out
```

`PocketHub.Pc.Core` (HTTP API, pairing, watchdog and idle-sleep rules) is plain .NET and its tests run on Linux too. `PocketHub.Pc.Windows` is the tray app and the Windows calls (sleep, idle time, services, scheduled task, firewall). CI builds both on `windows-latest`; run the **Windows** workflow with *release* ticked to publish a GitHub release.
