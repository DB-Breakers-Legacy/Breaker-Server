# Host a game for your friends

Run the server on your own PC and play with friends over your own Tailscale network. Nobody else is needed, and nothing
is opened to the internet.

- **One person is the host.** Their PC runs the server, and they can play on it at the same time. Start at [Host](#host).
- **Everyone else joins.** Send them to [Join a friend's server](#join-a-friends-server).

You don't have to type any commands except one to download the files. The rest is double-clicking files in the `selfhost` folder:

| File | Who | What it does |
|---|---|---|
| `host-setup.cmd` | host, once | sets up the server and the host's own game |
| `host-start.cmd` | host, every time | starts the server and shows its address |
| `join.cmd` | friends, once | sets up the game for the host's server |
| `undo.cmd` | everyone | back to the normal game |
| `restore-saves.cmd` | only if needed | puts a save backup back |

**What works:** two players have played full matches this way. **Three or more has not been tried yet.** XP and Zeny are
not saved after a match.

**Your real character:** the setup backs up your saves first and plays under a made-up SteamID, which has its own save
folder. You start with a new character. Never put your real SteamID in the settings: you could lose your real character.

## Host

You need Windows 10 or 11, the game installed from Steam (Ver. 1.9.1.002), and the file `adjustmentdata.txt`. That file
is game data the server can't run without. It isn't in this repository, so **ask the team for it**.

### 1. Create your Tailscale network

1. Install [Tailscale](https://tailscale.com/download) and sign in. Your first sign-in creates your own network.
   **Were you in someone else's play test?** Then your PC may still be in their network. In the Tailscale app, open the
   account menu, add an account and choose your own network.
2. Recommended: limit what your friends can reach. By default everyone in the network can reach everything on all its devices.
   Open [Access controls](https://login.tailscale.com/admin/acls), choose the JSON editor, replace the text with the contents of
   [`selfhost/tailscale-policy.hujson`](../selfhost/tailscale-policy.hujson) and save. Skip this if you already use Tailscale
   for other things with your own rules; add the second rule from the file to yours instead.
3. Open [Users](https://login.tailscale.com/admin/users), choose **Invite external users** and invite each friend as a **Member**.
4. When a friend has signed in, they show up there with **Needs approval**. Open the menu on their row and choose **Approve**.

The free plan allows 6 users. Invite your friends as users: sharing only your PC with them isn't enough, because the games
also connect directly to each other.

### 2. Download the files

1. Install [Git](https://git-scm.com/download/win) (keep the default options).
2. In File Explorer, open your user folder (`C:\Users\<you>`). Click the address bar, type `cmd` and press Enter. Don't use
   Desktop or Documents if OneDrive syncs them.
3. Run `git clone https://github.com/DB-Breakers-Legacy/Breaker-Server.git`
4. Put `adjustmentdata.txt` in the new `Breaker-Server\runtime-data` folder.

Optional, for real match scores: if the team also gave you `battle-result-key.txt`, put it in the same folder. Without it
every player gets the same score. Don't share either file publicly.

### 3. Set up (once)

1. Close the game.
2. In `Breaker-Server\selfhost`, double-click **`host-setup.cmd`**. Don't run it as administrator.
3. Type your player name. If it offers to install the .NET SDK, press Enter. When Windows asks for permission, click **Yes**.
   If you played on someone else's server before, it asks whether yours is that same server: type **n**.
4. Wait for the green **READY**. If it says **STOPPED**, it also says why; fix that and run it again.

### 4. Start the server (every time)

1. Double-click **`host-start.cmd`** and type how many people are playing, you included. The match starts only when exactly
   that many are searching. To change the number, press Ctrl+C in the window and start it again.
2. Wait for the line `Now listening on`. If Windows Firewall asks about BreakerServer, click **Allow**.
3. Send your friends the address it shows (`100.x.x.x`). It normally stays the same.
4. Keep the window open and your PC awake, and don't click inside the window: selecting text there can pause the server. Then [play](#play).

## Join a friend's server

You need Windows 10 or 11 and the game installed from Steam (Ver. 1.9.1.002). Ask the host for a **Tailscale invite** and the
**server address**.

1. Install [Tailscale](https://tailscale.com/download), open the invite and sign in. Sign in to the Tailscale app with the same
   account. Tell the host, because they have to approve you.
2. Install [Git](https://git-scm.com/download/win) (keep the default options). In File Explorer, open your user folder
   (`C:\Users\<you>`), click the address bar, type `cmd`, press Enter and run
   `git clone https://github.com/DB-Breakers-Legacy/Breaker-Server.git`
3. Close the game. Ask the host to start the server.
4. In `Breaker-Server\selfhost`, double-click **`join.cmd`**. Don't run it as administrator. Type the server address and your
   player name. When Windows asks for permission, click **Yes**.
5. Wait for the green **READY**. If it says **STOPPED**, it also says why; fix that and run it again.

You only do this once per server. Next time, turn on Tailscale and start the game.

## Play

1. Open the game's `bin` folder (Steam: right-click the game > Manage > Browse local files) and double-click
   **`DRAGON BALL THE BREAKERS.exe`**. Don't start it from Steam. If Windows Firewall asks about the game, click **Cancel**:
   the setup already added the right rules.
2. The first time: press **Esc** (Cancel) when the game asks to adjust settings. After that, **accept** the privacy policy. Don't press Esc there, because declining makes this SteamID unusable. Then
   create a character and finish the tutorial.
3. Agree on **one Raider**. Everyone else is a Survivor.
4. In the lobby, press **Enter**, choose **Online Match** and press **Space**.
5. Choose your role (**D** switches to Raider) and press **Space**.
6. Press **Enter** once more to **begin matchmaking**. You are searching only when you see **MATCHMAKING** and a timer in the
   top left. This step is easy to miss.

There is no invite or room code: the match starts by itself once everyone is searching. The counter may say `1/8`; that's
normal. Keep moving in the match, because the game removes players who stand still for about 2 minutes.

## Back to the normal game

Close the game and double-click **`undo.cmd`**. It puts the original DLL back and removes the firewall rules. Until you do
this, the game can't reach the official servers. To play with friends again, run `join.cmd` or `host-setup.cmd` again; you
keep the character you made there.

Your real saves should be untouched. If something is wrong with them, `restore-saves.cmd` puts back a backup from
`C:\Users\<you>\Breakers-save-backup-<date>`. It keeps the current saves under another name.

## If something goes wrong

| Problem | What to do |
|---|---|
| `The server at 100.x doesn't answer` | Is `host-start.cmd` running? Is Tailscale on for both of you, in the **host's** network? Did the host approve you? |
| The game can't connect, and it worked before | Your or the host's Tailscale address may have changed. Run `join.cmd` (or `host-setup.cmd`) again. Answer **y** when it asks if it is the same server, so you keep your character |
| Everyone is searching, but no match starts | The number typed in `host-start.cmd` must be exactly the number of people searching, with exactly one Raider. Everyone needs the **MATCHMAKING** timer |
| `startup information is not genuine` (320001603) | Nobody was the Raider |
| `game data contains old data` | The server didn't get `adjustmentdata.txt`. Start it with `host-start.cmd` |
| The game closes right away | Look at the end of `bin\BreakersRevived\Logs\BreakersRevived.log`. If it mentions a real Steam account, the `steamid` in `steam_config.ini` is wrong: delete that file and run the setup again |
| `The game's original steam_api64.dll is missing` | Steam: right-click the game > Properties > Installed Files > Verify integrity. Then run the setup again |
| Steam updated or repaired the game | Run the setup again |

Asking for help? Send the time, a screenshot, `bin\BreakersRevived\Logs\BreakersRevived.log` from the game folder and, from
the host, the newest file in `runtime-data\logs`. Send them privately: they contain Tailscale addresses.

## Good to know as a host

- **Updating:** stop the server, open `cmd` in the `Breaker-Server` folder as before, run `git pull`, then run `host-setup.cmd`
  again. Your friends do the same with `join.cmd`.
- **Don't delete the `Breaker-Server` folder.** `breaker.db` and `account-token-secret.key` in `BreakerServer\BreakerServer` hold
  everyone's accounts. Without the key, everyone has to create their character again. Copy both files if you move to another
  PC, and never share the key.
- **Only for people you trust.** The server doesn't check who someone is. It listens on your Tailscale address and on your own
  PC, never on your home network or the internet.
- What the setup changes: `steam_api64.dll` in the game's `bin` folder (the original is kept next to it), the `BreakersRevived`
  folder there, and the Windows Firewall rules in the group "Breakers Tailscale test". The scripts are in `scripts`.
