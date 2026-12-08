# Breaker-Server

Community server-preservation reimplementation for **DRAGON BALL: THE BREAKERS**
(title id `025348`), so the game remains playable after the official servers
shut down. Ported from the reference custom server ("ProjectTemporal") and
rewritten in **C# / ASP.NET Core** for continued development and public release.

GPL-3.0. Not affiliated with Bandai Namco. Never point this at official
infrastructure, Steam, or real player accounts — it is for local/private play
and preservation research only.

Current state: **two real players can find each other over Tailscale, play a full match, see their
results and queue again.** Tested with two automated game clients; more than two players is not tested yet.

Here for a play test? Go to [Join a play test](#join-a-play-test).

## Join a play test

For testers: no building, no server. You need a Windows PC, [Git](https://git-scm.com/download/win) and the game installed from
Steam (Ver. 1.9.1.002).

**Ask the host for:** a Tailscale invite, the server's address and your own test SteamID.

1. **Tailscale:** install it from https://tailscale.com/download and accept the invite. Run `tailscale ip -4` in PowerShell and
   send the `100.x` address to the host. The host sends everyone the other players' addresses.
2. **Get the files:** `git clone https://github.com/DB-Breakers-Legacy/Breaker-Server.git`
3. **Back up your saves:** copy `%LOCALAPPDATA%\BANDAI NAMCO Entertainment\DRAGON BALL THE BREAKERS\Saved\SaveGames` to a safe place.
4. **Add our DLL:** close the game and open its `bin` folder (Steam: right-click the game, Manage, Browse local files). Rename
   `steam_api64.dll` to `steam_api64.dll.steam-original.bak` and copy `playtest\steam_api64.dll` from the clone there.
5. **Settings:** create the folder `bin\BreakersRevived`, copy `steam_config.ini.example` from the clone into it, rename it to
   `steam_config.ini` and change these lines:
   ```ini
   steamid=<your test SteamID from the host, NEVER your real one>
   persona=<your player name>
   backend_host=<server 100.x>
   custom_server=<server 100.x>
   bind_address=<your own 100.x>
   discovery_targets=<the other players' 100.x, separated by commas>
   allowed_networks=127.0.0.0/8,100.64.0.0/10
   ```
6. **Firewall:** in PowerShell as Administrator, in the cloned folder. It keeps the game on our Tailscale network:
   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\set-tailscale-firewall.ps1 -GameExe "<game folder>\bin\DRAGON BALL THE BREAKERS.exe" -BlockGameOutbound
   ```
7. **Play:** keep Tailscale connected and start the game from Steam. The first time, create a character and do the tutorial.
   Then choose Online Match, pick your role (agree on **one Raider**, the rest Survivors) and begin matchmaking. Keep moving in
   the match: the game removes a player who stands still for about 2 minutes.

**Something went wrong?** Send the host the time, a screenshot and `bin\BreakersRevived\Logs\BreakersRevived.log`.

**Back to the normal game:** delete our `steam_api64.dll`, rename the `.bak` file back, and run the firewall script with `-Remove`.

**For the host:** start the server as in [Play with someone over Tailscale](#5-play-with-someone-over-tailscale), with
`Breaker__CasualMatchmaking` = `players` and `Breaker__MatchSize` = the number of players. Give every tester a made-up SteamID at
least 10 apart (the DLL adds the number of the running game copy). The
tailnet's access rules must let testers reach the server (TCP 5000, UDP 7099-7100 and 3478-3479) and each other (UDP).
After a change in `steam_api64`, rebuild the DLL and replace `playtest\steam_api64.dll` (now built from d197835).

## Components

1. **HTTP API** — ASP.NET Core backend (`BreakerServer/`) implementing the
   game's HTTP endpoints, request handling, MessagePack responses, session
   state, authentication, configuration, and supporting services.

2. **Diarkis protocol** (`BreakerServer/Protocol/` and `BreakerServer/Network/`)
   — C# implementation of the Diarkis RUDP protocol used by the game, including
   datagram handling, command envelopes, session packets, fragmentation, and
   protocol-specific message processing.

3. **Diarkis UDP services** (`BreakerServer/Network/`) — integrated UDP
   services used for matchmaking and session communication. Session state and
   keys are maintained by the server process so the HTTP and UDP systems can
   share the same runtime state.

4. **STUN** (`BreakerServer/Stun/`) — built-in C# STUN emulation used by the
   client for network discovery. The server listens on the configured STUN
   ports, including UDP 3478 and 3479.

## How to run it

Windows 10/11 PowerShell, run from the repo root.

### What you need

| What | For | Get it |
|---|---|---|
| .NET SDK 10 | the server | `winget install Microsoft.DotNet.SDK.10` |
| Visual Studio 2022 or Build Tools, "Desktop development with C++" + Windows 11 SDK | building `steam_api64.dll` | `winget install Microsoft.VisualStudio.2022.BuildTools`, then add the workload |
| `runtime-data\adjustmentdata.txt` | matchmaking | **not in git** (captured game data): get it from a teammate, see `runtime-data\README.md` |
| The game, installed from Steam | playing | |
| Tailscale | only for playing with someone on another PC | https://tailscale.com/download |

### 1. Build and test

```powershell
dotnet test BreakerServer/ProtocolTests/ProtocolTests.csproj        # all should pass
dotnet build BreakerServer/BreakerServer/BreakerServer.csproj

# The DLL: open "Developer PowerShell for VS 2022" in the repo root
msbuild steam_api64\steam_api64.vcxproj /p:Configuration=Release /p:Platform=x64 /m
#   -> Bin\Release\steam_api64.dll
```

### Protect your save before you play

> **Never put your real SteamID in `steam_config.ini`.** Use a made-up one, for example `7656119990000xxxx`.
> The game picks its save folder from that SteamID. With your real one it would open your real save, and because
> this server's login id is not the official one, the game treats that save as someone else's and starts character
> creation over it: your official character can be lost.

- **Back up your saves first:** copy `%LOCALAPPDATA%\BANDAI NAMCO Entertainment\DRAGON BALL THE BREAKERS\Saved\SaveGames`
  somewhere safe before the first run with this DLL, and again before you update the server.
- **Server updates can reset characters made on this server.** The login id became 18 digits on 2026-11-30 (the game's
  P2P session needs numeric ids). A character created on a server from before that change has to go through
  character creation once more after the update. This only affects saves made with this DLL, under the made-up SteamID.
- **The DLL guards you too:** at every start it copies `SaveGames` to `Saved\BreakersRevived-save-backups\<date-time>`
  (newest 10 kept; `save_backup_keep=<n>` changes that, `save_backup=0` turns it off). If `steamid` is a Steam account
  that has signed in on this PC, it stops with an error before the save is read: the game exits, and the reason is in
  `bin\BreakersRevived\Logs\BreakersRevived.log`.
- The DLL never touches Steam: it always runs offline, and without `steam_config.ini` it uses its own made-up default
  SteamID. Your normal game comes back when you swap the original `steam_api64.dll` back, or with Steam's
  "Verify integrity of game files".

### 2. Put the DLL in the game (once per PC)

1. Close the game. Open the game's `bin` folder
   (e.g. `...\steamapps\common\DRAGON BALL THE BREAKERS\bin`).
2. Rename the original `steam_api64.dll` to `steam_api64.dll.steam-original.bak` and copy
   `Bin\Release\steam_api64.dll` in its place. To play normally again, swap them back.
3. Copy `steam_config.ini.example` to `bin\BreakersRevived\steam_config.ini`.
   **Every player needs a different, made-up `steamid`** in it, never their real one (see above). The defaults keep everything on this PC
   (`127.0.0.1`), with LAN broadcast off.

### 3. Start the server

```powershell
powershell -ExecutionPolicy Bypass -File scripts\start-breaker-server.ps1        # -Capture, -StunDebug, -CustomNews
```

Wait for `Now listening on: http://127.0.0.1:5000`. Keep the window open; Ctrl+C stops the server.
On its first run the server creates `breaker.db` and `account-token-secret.key` (both gitignored, never
commit them). Don't delete the key: it keeps each account's userId, and without it the game throws away
local saves.

### 4. Play on this PC

Start the game from Steam. It logs in to your server and reaches the lobby; practice against the Raider
bot works. Logs: the server window, and `bin\BreakersRevived\Logs\BreakersRevived.log` in the game folder.

### 5. Play with someone over Tailscale

What works today: both players connect to one server, log in, reach the lobby and play practice. Casual
matchmaking fills the room with bots by default, so each player gets their own match. Real-player
matchmaking exists and by default **waits for 8 real players** before a match starts (see the settings below); turn it on before starting the
server with `$env:Breaker__CasualMatchmaking = "players"` (default `bots`). Playing a match with just two
real players: set `$env:Breaker__MatchSize = "2"` as well (milestone M2 in `docs/tailscale-matchmaking-plan.md`, which also has the full checklist).
Two real game clients can play a full match over Tailscale, see their results and queue again; more than two players is not tested yet.
If a player crashes or never connects after a match is found, the others go back to searching after 30 seconds.

Match scores: set `$env:Breaker__BattleResultKey` to the game's key (32 hexadecimal characters; where it is:
`docs/new-matchmaking-research.md`, "Scores (E3)"). Without it every player gets the same base score.

Settings for players mode (environment variable form `Breaker__<Name>`, or `appsettings.json`), checked at start-up:

| Setting | Meaning | Default | Valid |
|---|---|---|---|
| `MatchSize` | Slots per match | 8 | 1-8 |
| `MinHumans` | Humans to wait for before bots may fill the match | 1 | 1-`MatchSize` |
| `FillWithBots` | Fill empty slots with bots (server-side bot members are not yet checked against the real client (B5); host-only bots are milestone D) | `false` | `true`, `false` |
| `FillAfterSeconds` | How long the oldest queued player waits for more humans before the fill | 30 | 0-86400 |

A match forms as soon as `MatchSize` humans are queued. With `FillWithBots` on, it also forms once at least
`MinHumans` are queued and the oldest has waited `FillAfterSeconds`; bots take the remaining slots.

1. Both PCs join the same tailnet. Each player runs `tailscale ip -4` and shares the `100.x` address.
2. Firewall, recommended, in an elevated (Run as Administrator) PowerShell. Host:
   `powershell -ExecutionPolicy Bypass -File scripts\set-tailscale-firewall.ps1 -Server -GameExe "<game folder>\bin\<game exe>" -BlockGameOutbound`.
   The other player runs the same without `-Server`. It allows the server and game ports only from Tailscale
   addresses, and blocks the game's traffic to anything outside the tailnet. `-Remove` deletes the rules.
3. Host starts the server on its Tailscale address. It still listens on `127.0.0.1`, and never on `0.0.0.0`:
   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\start-breaker-server.ps1 -TailscaleIP <host 100.x>
   ```
4. Each player edits `bin\BreakersRevived\steam_config.ini` (keep your own, different, made-up `steamid`; never your real one):
   ```ini
   backend_host=<host 100.x>                ; the host uses its own 100.x too
   bind_address=<my 100.x>
   discovery_targets=<the other player's 100.x>
   lan_broadcast=0
   allowed_networks=127.0.0.0/8,100.64.0.0/10
   ```
5. Check before playing: `Get-NetUDPEndpoint -LocalPort 47584,7099,7100,3478,3479` lists only `100.x` and
   `127.0.0.1` addresses, never `0.0.0.0`.

### Diarkis session keys (optional)

Diarkis session keys need no setup: the server issues a fresh set of four
16-byte keys for every session (battle/get_diarkis_matching_server_info and
battle/get_connection_server_info), as the official server did. For debugging you
can pin one fixed set by setting all four as 32-character hex strings (environment
variables or .NET user-secrets, never `appsettings.json`):

```powershell
# optional, debugging only
$env:Breaker__DiarkisIvKey = "<32 hexadecimal characters>"
$env:Breaker__DiarkisAesKey = "<32 hexadecimal characters>"
$env:Breaker__DiarkisSidKey = "<32 hexadecimal characters>"
$env:Breaker__DiarkisHashKey = "<32 hexadecimal characters>"
```

```powershell
dotnet restore BreakerServer/ProtocolTests/ProtocolTests.csproj
dotnet build BreakerServer/BreakerServer/BreakerServer.csproj
dotnet run --project BreakerServer/BreakerServer/BreakerServer.csproj
```

Open `BreakersRevived.sln` in Visual Studio to work on the full solution. The
native `steam_api64` project requires the Visual Studio C++ workload.

Use this authentication and protocol implementation only for local/private
emulation. It does not validate tickets with Steam.

## Development

- `dotnet build BreakerServer/BreakerServer/BreakerServer.csproj` — build the managed server.
- `dotnet run --project BreakerServer/BreakerServer/BreakerServer.csproj` — start the local server.
- `dotnet test BreakerServer/ProtocolTests/ProtocolTests.csproj` — run protocol, registry, and HTTP integration tests.
- Server systems are separated into dedicated C# components under
  `BreakerServer/`, including authentication, configuration, endpoints,
  networking, protocol handling, services, STUN, and data handling.

## Known issues / deliberate omissions

- XP, Zeny and other match rewards are not saved yet.
- Match/session behavior is still being implemented. `Breaker:CasualMatchmaking` = `bots` (default) gives
  each player their own match with bots; `players` matches real players and waits for `MatchSize` of them (default 8).
- `docs/running-the-server.txt` describes the original dev PC (its `D:\` paths); on other PCs use the
  steps above.
- Some responses and game data are still placeholders while the remaining
  protocol behavior is researched and implemented.
- Canned leaderboard entries are synthetic placeholders.
