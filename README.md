# Breaker-Server

Community server-preservation reimplementation for **DRAGON BALL: THE BREAKERS**
(title id `025348`), so the game remains playable after the official servers
shut down. Ported from the reference custom server ("ProjectTemporal") and
rewritten in **C# / ASP.NET Core** for continued development and public release.

GPL-3.0. Not affiliated with Bandai Namco. Never point this at official
infrastructure, Steam, or real player accounts — it is for local/private play
and preservation research only.

Current state: **two real players can find each other over Tailscale, play a full match, see their
results and queue again.** Tested with automated game clients and in a play test with a real player on their own PC; more than two
players is not tested yet.

**Want to play?** [Host a game for your friends, or join one](docs/self-hosting.md): a step-by-step guide with
double-click setup files in `selfhost\`. No building of the DLL, no editing of settings.

## Join a play test

Follow [Join a friend's server](docs/self-hosting.md#join-a-friends-server). Ask the host for a Tailscale invite and the
server address.

**For the host:** start the server with `selfhost\host-start.cmd` as in [the guide](docs/self-hosting.md#host). The tailnet's access
rules must let testers reach the server (TCP 5000, UDP 7099-7100 and 3478-3479) and each other (UDP).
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
server with `$env:Breaker__CasualMatchmaking = "players"` (default `bots`). `start-breaker-server.ps1 -Players <n>` sets this
and the match size for exactly n players (milestone M2 in `docs/tailscale-matchmaking-plan.md`, which also has the full checklist).
Two real game clients can play a full match over Tailscale, see their results and queue again; more than two players is not tested yet.
If a player crashes or never connects after a match is found, the others go back to searching after 30 seconds.

Match scores: put the game's key in `runtime-data\battle-result-key.txt`, or set `$env:Breaker__BattleResultKey` (32 hexadecimal characters; where it is:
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

Steps: [docs/self-hosting.md](docs/self-hosting.md). The scripts behind it, for development:

- `scripts\setup-game.ps1` backs up the saves, installs the DLL, writes `steam_config.ini` and adds the firewall rules;
  `scripts\undo-game.ps1` reverses it.
- `scripts\start-breaker-server.ps1 -TailscaleIP <host 100.x> -Players <2-8>` listens on that address and `127.0.0.1`, never on `0.0.0.0`.
- Check: `Get-NetUDPEndpoint -LocalPort 47584,7099,7100,3478,3479` lists only `100.x` and `127.0.0.1` addresses.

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
