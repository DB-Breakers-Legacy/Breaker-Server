# Matchmaking plan - live task tracker

Branch `matchmaking-new`. This file is the task-level source of truth for getting casual matchmaking working
(MVP: 4 humans, no bots, decided 2026-11-30; 1.0: up to 8 humans). The goals, milestone acceptance criteria and toolset are in the
roadmap doc "Breakers Revived: matchmaking roadmap (MVP and 1.0)" (claude.ai artifact
https://claude.ai/artifact/KZViPgR43jnmqAfHhtkEVB); this file tracks what is done, in progress and blocked.

## How to keep this file current (coding agents)

Update it in the same commit as the work, never "later":

- **Task done:** tick it (`- [x]`), append ` - done YYYY-MM-DD, <commit or run>` with the evidence: commit hash,
  `F:\sandbox\runs\<run>\result.json`, or test name. A task is done only when its check passed (game scenarios:
  3 times in a row).
- **Task started:** append ` - in progress (YYYY-MM-DD)`.
- **Blocked:** add a row to "Blockers" (date, task, what blocks it, what's needed and from whom) and append
  ` - BLOCKED, see B<n>` to the task. When it clears, mark the blocker resolved with the date and how.
- **New task discovered:** add it under its milestone with the next ID; say why in one line.
- **Milestone status changed** (not started / in progress / done / blocked): update the status table below
  **and** the roadmap doc's "Status" section, in the same session.
- Findings from reverse engineering go to `docs/new-matchmaking-research.md`; link the entry from the task.
- **Before starting a milestone**, write its superpowers implementation plan in `docs/superpowers/plans/` (task
  headings `### Task <ID>: ...` using this file's IDs) and link it under the milestone. This file stays the index.
- Keep entries one line where possible. Don't delete history; strike or mark superseded instead.

## Status

| Milestone | Status | Updated |
| --- | --- | --- |
| A. VM fleet | in progress (template built, Tailscale key ready) | 2026-11-29 |
| B. Real-player queue (server) | done (server, synthetic clients; real-client check in E1) | 2026-11-29 |
| C. Shared connection room (server) | done (server, synthetic clients; real-client check in E1) | 2026-11-30 |
| D. Bots (DLL) - post-MVP | parked: human-only MVP (decision 2026-11-30); bots stay a testing/debugging option (casual_bots, bots-solo); D1 static pass: host-only bots LIKELY don't sync | 2026-11-30 |
| E. MVP-1: 2 humans, no bots | done (E1: full match, results, requeue, 3/3 with automated clients over Tailscale; E2: cancelling works; E3: real scores; C5: a lost player no longer strands the others); follow-ups E4-E6, E8 (live check), E9, E10 open | 2026-12-07 |
| F. MVP: 4 humans, no bots | not started | 2026-11-30 |
| G. 1.0: up to 8 humans | not started | 2026-11-29 |
| H. Harness additions | in progress | 2026-11-29 |

## Blockers

| ID | Date | Task | Blocked by | Needs | Status |
| --- | --- | --- | --- | --- | --- |
| B1 | 2026-11-30 | A5 | 2nd game copy in one VM hung before the engine started (1 run); vm1 display froze, AppSandbox API wedged and had to be ended by the project lead | A careful repeat: wait for "GPU copy complete" after boot, stagger launches with ini = account-1 per copy, capture the hung thread's start address. Not needed for E (1 copy per VM); needed before F's VM count | resolved 2026-11-30: no longer needed - F is played by other players on their own PCs (project lead) |

## Priorities and decisions (project lead, 2026-11-30)

Work order: **B** (plan `docs/superpowers/plans/2026-11-29-real-player-queue.md`, run unattended) → **D1** research
(biggest unknown) → **A** (A6, A9, A1-A3, A5) → **C** → **D2-D4** → **E** → **F**.

| Question | Decision |
| --- | --- |
| What counts as a "human" for E1/F1 | Automated real game clients (`play.ps1`) for the 3-in-a-row; then one run with real people (F3) |
| Where the 4 clients run | ~~2 test VMs x 2 game copies~~ superseded 2026-11-30: E (2 humans, no bots) runs on the 2 test VMs, 1 copy each; the 4-player test (F) is done as MVP testing with other players on their own PCs over Tailscale |
| Where BreakerServer runs | In `breakers-vm1`, next to its 2 game copies; `vm2` connects over the tailnet |
| Raider in the MVP match | A human (automated client queued as Raider, hosts); the other humans are Survivors, no bots |
| If host-added bots don't sync (D1) | Research first; bring the evidence and options to the project lead before building a fallback |
| In-match behaviour of automated clients | Simple input loop so they stay active; match ends on its timer (H6) |
| Real-people run | Project lead + up to 3 testers on their own PCs over Tailscale (needs G5 before F3) |
| VM targeting in scripts | `-Vm <name>` parameter, default AppTesting, id looked up by name through the API (A9) |
| AppTesting | Shrink to 8 GB; stopped while the test VMs run (ask first if the project lead is using it) |
| Publishing | Push `matchmaking-new` as a backup after each milestone, after asking. PRs into `main`: one squashed commit per milestone, after a secrets/private-data review (first: PR #8, 2026-11-30) |
| Two-player target (E) | ~~2 humans + bots (E1) stays the goal~~ superseded 2026-11-30: **human-only MVP** (E: 2 humans, F: 4 humans, no bots). Bots stay a testing/debugging option (DLL `casual_bots`, harness `bots-solo`) and a post-MVP feature (D). Order: E → F → (post-MVP) D. |

## A. VM fleet

- [x] A0 Windows template `breakers-win11` on `F:\sandbox` (96 GB, SSH + AppSandbox key) - done 2026-11-29, template-9cd34fbb7f37c210
- [x] A0b Tailnet policy (test VMs `tag:breakers-test`, reach only each other) and reusable tagged auth key - done 2026-11-29, tooling `tailscale/policy.hujson` (4a61ce0)
- [x] A0c Seed for new VMs: account key + golden accounts in `F:\sandbox\seed\` - done 2026-11-29
- [x] A1 `vm/new-testvm.ps1`: create from template, wait for SSH, install tools, copy game, seed key + accounts, deploy server + DLL - done 2026-11-30, tooling 92b3003, breakers-vm1 (game copy 2.3 min; BreakerServer task Running, :5000 listening; rerun skips tools/game/seed)
- [x] A2 Create `breakers-vm1` and `breakers-vm2`; each reaches the lobby with test1 (`play.ps1 -Until lobby`) - done 2026-11-30: vm1 test1 `F:\sandbox\runs\20261130-014647`, vm2 `<vm id>` test2 `F:\sandbox\runs\20261130-020635` (lobby screenshots in both); tooling a9a7ca9, 52f7ff9
- [x] A3 Join both VMs to Tailscale (key via temp file, deleted after); VM-to-VM reachable on 5000/7099-7100/3478-3479 - done 2026-11-30, tooling d592844: vm1 and vm2 got tailnet addresses (direct, 1 ms); TCP 5000/7099/7100 + UDP 7099/7100/3478/3479 reachable both ways (generic listeners, not game traffic); temp key files gone, 0 `tskey-` in logs
- [x] A4 Topology per run in `setup-play.ps1` / `play.ps1`: loopback, VM network or tailnet; server bind, `backend_host`, `allowed_networks` and the game firewall rules from live addresses - done 2026-11-30, tooling 83768dd `vm/set-topology.ps1 -Vm <name> -Topology loopback|tailnet [-ServerVm] [-Mode players -MatchSize 2 -MinHumans 2]` (VM network not built: tailnet only). Live: vm1 server listening on its tailnet address (UDP 7099/7100/3478/3479, HTTP 5000), vm2 client reaches it (TCP 5000 True, HTTP 200), vm2 server stopped; vm2 loopback -> tailnet round trip clean (health ok, loopback rules restored). A redeploy resets a VM to loopback
- [ ] A5 Can one VM run 2 game copies? Record the answer (decides VM count for F) - result 2026-11-30: NOT SETTLED, leaning no (1 run, repeat blocked by wedged AppSandbox API): 2nd copy hung pre-engine, unkillable, needed reboot; 1 copy = 2.6 GB private of 8 GB; evidence F:\sandbox\runs\20261130-022039-a5, research "A5" - DESCOPED 2026-11-30 (F uses other players' PCs, not 2 copies per VM; see B1)
- [x] A6 Shrink AppTesting to 8 GB RAM - done 2026-11-30, API `PUT /vm-ids/<AppTesting id> {ramMb:8192}` (was 16000); guest reports 8 GB, BreakerServer task running, :5000 listening
- [x] A7 Ubuntu analysis VM: Ghidra (headless) + rea CLI pinned from the official npm package; game exe copied in; Ghidra project seeded with known names (decomp.anything exports, `name_guesses`) - done 2026-11-30: `breakers-re` (Ubuntu 26.04 GA ISO; 26.04.1 fails in AppSandbox 0.1.12, upstream #206/PR #260), Ghidra 12.2 + JDK 25 + rea-agents 7.0.0, the team's analyzed project opened by rea (program SHA-256 = the VMs' exe); tooling `vm/re-setup.ps1`, `vm/re.ps1` (~11 s per lookup). First finds: room pushes need version 1 (fixed, 354d230), the client's Diarkis command table (103 RoomBroadcast, 127 RoomStartP2PSync)
- [ ] A7b Fresh, independent Ghidra analysis of the current exe (optional build step `vm/re-fresh.ps1`, `vm/re.ps1 -Fresh`) - follow-up (project lead, 2026-11-30). Tried 2026-11-30, all failed: rea's own import was OOM-killed at 4 and 2 CPUs (6 GB VM; /tmp is a RAM tmpfs, fixed with TMPDIR on disk), then Java heap at the default 2 GB, then OOM-killed with 8 GB heap + 4 CPUs in a 12 GB VM, then Ghidra "Can't checkpoint with locked buffers" / "Import failed" (rea checkpoint mode); `analyzeHeadless -import` into ~/re/fresh ran out of Java heap: the exported MAXMEM was probably not honored (default 2 GB). Next: set the heap in `support/launch.properties` (VMARGS_LINUX -Xmx6g) or the analyzeHeadless MAXMEM line, VM at 12 GB with the test VMs stopped, 2 CPUs
- [ ] A8 GPU/RAM check with 2-4 game copies running at once
- [x] A9 `-Vm <name>` on `asb.ps1`, `play.ps1`, `harness.ps1` and the deploy scripts (default AppTesting; id from `/v1/vms` by name) - needed before A1 (decision 2026-11-30) - done 2026-11-30, tooling 100fc84

## B. Real-player queue (server)

Implementation plan (superpowers format, run with subagent-driven-development): `docs/superpowers/plans/2026-11-29-real-player-queue.md`,
tasks B2a, B3, B2b, B4, B6a, B6b, B7 (B1 is done inside B2a/B2b; B5 is research on the real client, not in the plan).

- [x] B0 Protocol harness: synthetic clients in the live message format; bots-mode flow passes - done 2026-11-29, 52e5a95 (`ProtocolTests/Harness`)
- [x] B1 Un-skip `PlayersMode_TwoClients_ReachTheSameMatch`; parameterise the harness by humans / bots / desired roles - done 2026-11-29, PlayersMode_TwoClients_ReachTheSameMatch
- [x] B2 Players mode on the live `GameMessage` format (serial echo, paging, `userData` object, string stage ID, 10/11 roles, delayed 12105, 12102 roster, 12120 after 12005) - done 2026-11-29, PlayersMode_TwoClients_ReachTheSameMatch
- [x] B3 Matchmaking settings: `MatchSize`, `MinHumans`, `FillWithBots`, `FillAfterSeconds` - done 2026-11-29, MatchmakingCoordinatorTests.FillWithBotsFormsAfterFillAfterSeconds
- [x] B4 Role list: exactly one Raider (human or bot); honour `desiredRole`; one deterministic host per match - done 2026-11-29, RoleList_HasExactlyOneRaider
- [ ] B5 How bots appear in the role list / member lists for a mixed match (research: what the client expects)
- [x] B6 Every casual request answered (12000-12017 incl. 12004/12006/12008/12011); cancel, disconnect and timeout leave no state - done 2026-11-29, LeaveAfterMatchFound_NotifiesTheOthers
- [x] B7 Fake-client tests with 2, 4 and 8 clients pass in `-Scenario protocol` - done 2026-11-29, PlayersMode_NClients_ReachOneMatch
- [x] B8 `MatchmakingCoordinator.DropForRejoin` (`MatchmakingCoordinator.cs:309`) leaves a stale `_activeBattles` entry when a player requeues on an open matching session and `battle/result` (`CompleteBattle`) never ran: the next match's `StartBattle` reuses the old battle id, and a pre-battle leave in the next match sends no 12116. Predates mm-c; add a failing test, then clear the entry on requeue - new 2026-11-30, from C's final review ("Declined to judge", `.superpowers/sdd/2026-11-30-connection-room/final-review.md`) - DONE 2026-11-30: `DropForRejoin` now removes the `_activeBattles` entry and dissolves only when no battle was active; tests `RequeueAfterUnfinishedBattle_ClearsTheBattleEntry`, `LateBattleResultAfterRequeue_KeepsTheNewQueueEntry`; suite 185 passed.

## C. Shared connection room (server)

- [x] C0 One user id between ApiEndpoints and MatchmakingCoordinator: the casual queue keys players by the 32-char login token, the battle API calls (HasConnectionRoom/StartBattle/CompleteBattle) use the decimal user id, so _activeBattles never fills for live-frame players and groups are never freed after a match; map token<->id (AuthSessionRegistry) or key the API calls by token, with a cross-space test - blocker for C (final review of B, 2026-11-30) - done 2026-11-30, branch mm-c0: every coordinator call in ApiEndpoints uses the authenticated session's token (`CoordinatorUserId` -> `RequestIdentityResolver.ResolveSession(body).Session`); ApiIntegrationTests.BattleStartAndResult_UseTheQueueIdentity (red before, green after; suite 160 passed)
- [x] C1 All N players attach to one connection room; 22100 all-joined lists everyone - done 2026-11-30, PlayersMode_NClients_AllJoinOneConnectionRoom (n = 2, 4, 8; red before: no 23000 within 5 s; suite 166 passed). Players-mode 22xxx is on the live GameMessage frame (CsmsCodec and the redirect are off the 22xxx path); 23000/23001 `{status:0, diarkisRoomId:"<battleRoomId>-conn"}`; 22100 when the last human attaches; a 22xxx without a match gets the bots-mode single-player answer; cmd 115 and cmd 102 (RoomLeave, version 1) -> status 1 empty (102: review fix, PlayersMode_RoomLeaveFromMember_GetsTheBotsModeAnswer; suite 167 passed), cmd 127 unanswered
- [x] C2 22004 SDP from each player reaches every other player (real `pf_uid` / `p2p_uid`) - done 2026-11-30, PlayersMode_NClients_SdpReachesEveryOtherPlayer (n = 2, 4, 8; red before: no 22104 within 5 s; suite 171 passed). 22004 -> 23004 `{status:0}` to the sender, then 22104 `{userId: sender, sdpData}` to every other member in room order, each on its receiver's own header; `sdpData` stored and forwarded as the exact string (PlayersMode_SdpIsForwardedVerbatim, duplicate `pf_uid` keys); the server never edits `pf_uid` / `p2p_uid`. 22004 from a matched player in no room -> 23004 `{status:0}` + warning
- [x] C3 22002 is the end-of-match report (not Leave); 22005 lists every player - done 2026-11-30, PlayersMode_BattleFinish_ReportThenCheckListsEveryPlayer (n = 2, 4, 8; red before: 23005 had no userList; suite 177 passed). 22002 -> 23002 `{status:0}`, the member is marked finished and stays in the room, no 22105, the report list is logged (Debug) and never parsed; 22005 -> 23005 `{status:0, userList:[{userId, isBattleFinished}]}`, every attached member in attach order; both answered after matchmaking forgot the player (PlayersMode_ReportAfterMatchingSessionClosed_IsAnswered); 22002/22005 from a matched player in no room -> `{status:0}` (22005 `userList: []`) + warning; any other 22000-22099 id -> `{status:0}` at id + 1000 + log line (PlayersMode_UnknownConnectionRequest_IsAnswered)
- [x] C4 Teardown + requeue with no leftover state (harness) - done 2026-11-30, PlayersMode_NClients_FinishTeardownAndRequeue_LeaveNoState (n = 2, 4, 8; red before: RoomCount 1 after teardown; suite 183 passed). RoomLeave (cmd 102) from a member -> status 1, empty, and the member leaves (body not parsed; the old 70-byte `Detach` and its notices to the others are gone); the second 102 comes from a non-member and gets the bots-mode answer; the last member out removes the room. The session listener's FIN / 30-min idle removal of a user's last session there detaches it from its connection room only, never from matchmaking (PlayersMode_SessionListenerFin_DetachesOnlyThatPlayer); a member who left stays in 22005 as finished. An attach to a new match's room leaves the old one (ConnectionRoomCoordinatorTests.AttachToANewRoom_LeavesTheOldRoom). Open matching sessions: battle/result (CompleteBattle) frees the players and the same sessions requeue (PlayersMode_MatchingSessionsStayOpen_CompleteBattleCleansUpAndRequeues); no 12116 in either path

- [x] C5 A player who never connects to a found match, or connects and drops before everyone joined, left the others on "Establishing the connection" for 180 s (320001606) - done 2026-12-07, d197835: 30 s from the match forming, then the missing player is taken out and the others search on (12123). `MatchDropoutTests`; live 3/3 with the Survivor killed, 3/3 with the Raider killed (`F:sandboxunsu-fix1..3-*`; before: `c5-baseline3-*`); the waiting player got the next match without input. The first run per role watched the waiting player for 200 s (past the old 180 s error), the others for 60 s. Open: a player who drops between all-joined and battle/start is left to the game's own 60 s limit

## D. Bots (DLL) - post-MVP

Parked 2026-11-30 (project lead): the MVP is human-only. Bots stay available for testing and debugging (DLL `casual_bots=1`, harness `bots-solo`); the tasks below resume after the MVP.

- [ ] D1 Research: does the game sync host-added bots to other players in a casual match? (practice add-bot path `sub_1408BF360`) - in progress (2026-11-30), static pass: see research log 2026-11-30
- [ ] D1b Log-only DLL diagnostic for the D1 runtime test: 8 lobby slots (role, control, owner, kind, name) at lobby start + every 2 s a character scan (class, slot, +0x1FC, position) on every client; two arms (host-only bots / every client adds the same bots) + pktmon on both VMs (needs A3 + C) - new 2026-11-30, from the D1 static pass
- [ ] D1c Decide the bot approach with the project lead from the D1b evidence (options in research log 2026-11-30: host-owned identical bots on every client / extra game copies as bot players / no bots for MVP)
- [ ] D2 DLL follows the server's host choice on every client (replaces "the survivor is always host")
- [ ] D3 Only the host adds bots; non-hosts add none (`casual_bots` behaviour per role)
- [ ] D4 Two real clients see the same bots in the same places (screenshots + DLL logs on both)

## E. MVP-1: 2 humans, no bots

- [x] E0 players-duo: 2 humans, no bots (vm1 Raider + server, vm2 Survivor over Tailscale), `harness.ps1 -Scenario players-duo` - done 2026-11-30, branch mm-e0 (e67e676; tooling players-duo 7c0d1c2): every rung passed 3/3 on the clean build (no experiments, no trace), run `F:\sandbox\runs\20261130-155623-players-duo-breakers-vm1`; also 3/3 in `20261130-152832`. Accounts `duo-r` (vm1, 76561199900000012) and `duo-s` (vm2, ...014). Last blocker (320001612): the client numbers P2P session members by stoull(user id), 0 for hex tokens, so the host dropped the non-host's join as its own echo; tokens are now 18 digits (1e3123e, AccountTokenIsEighteenDigitsTheP2PSessionCanNumber). Found with the DLL runtime trace (`session_trace=1`, a67a61e/29efcb6) + rea. Both experiments (101 member join, proactive 127) removed. Rungs corrected (tooling 9e29f44): only the host calls battle/start; P2P is Diarkis UDP, not emulated Steam packets. Research log: "Runtime trace, and the cause of 320001612"
  - [ ] E0b count direct peer packets in the p2p rung (DLL Winsock guard counter): p2p-connected proves 301 x2 + both in battle, not packets per direction - new 2026-11-30
  - [ ] E0c harness ledger records the main checkout's commit (d7680e67a31c) as "build", not the deployed build (429fc5b91bc8-dirty-...) - new 2026-11-30
  - [ ] E0d flaky protocol test: one of 199 failed once on the merged matchmaking-new (2026-11-30 16:2x, name not captured), then 3 uncached runs passed 199/199; PlayersMode_TwoClients_ReachTheSameMatch (5 s timing) failed the same way on 2026-11-29. Seen again in CI on PR #8 (2026-11-30, Windows runner, docs-only commit): ApiIntegrationTests.OfficialChecklistRoutesAnswerWithOfficialLayout(commonpurchase/get_catalog) got HTTP 500 from user/auth inside its Authenticate step; the rerun passed. Cause found and fixed 2026-11-30: test hosts running in parallel raced on account-token-secret.key (Windows read it while another host wrote it). Fix: the secret file is written to a temp name and renamed into place, readers retry, a racing second creator reads the first one's secret; each test host gets its own in-memory secret. Test AccountTokenSecret_ServersStartingTogether_ShareOneSecret (16 hosts at once; it caught a first fix that left 4 different secrets). Still open: NetworkScopeTests.DiarkisListenerBindsTheConfiguredAddressOnly failed once in CI (5 s wait for the UDP bind) - new 2026-11-30
  - [x] Non-hosts get 22100 only after the host's SDP - done 2026-11-30, branch mm-e0. Live: with 22100 to everyone on the last attach the non-host sent 22002 {isInterrupted:1} within ~0.5 s, left and showed 320001612 (run `F:\sandbox\runs\20261130-095711`); with the host's 22104 first it stayed and reached the P2P session layer (cmd 104; run `20261130-103307`, env-flag experiment). Now: the 22000 sender is the host and gets 22100 with the last attach; each non-host gets 22104 (host SDP) then 22100 after the host's first 22004 once all joined; a non-host attaching after the host's 22004 gets the stored SDP with its reply; a room with no 22000 keeps 22100-to-all. PlayersMode_NonHostsGetAllJoinedOnlyAfterHostSdp (n = 2, 4, 8; red before: a non-host got 22100 before the host's 22004), ConnectionRoomCoordinatorTests.HostSdpAfterAllJoined_ReleasesAllJoinedToNonHosts / HostSdpBeforeLastAttach_LateJoinersGetTheStoredSdpThenAllJoined; suite 188 passed
  - [ ] C6 session-room commands with live id lengths (104 done; 103/19/24/127 and the 127 mesh push still use 18-char uids and the 52-char room id) - new 2026-11-30. 104 done 2026-11-30, branch mm-e0: the room id after byte 0 is read without a length prefix (live `<battleRoomId>-conn`, or the legacy 52-char id), then the recipient block and the message; outgoing push unchanged. ConnectionRoomCoordinatorTests.RoomMessage_LiveLayout_RelaysToTheNamedRecipient (live bytes from run `F:\sandbox\runs\20261130-104027`, vm1 server.log 845-853; red before: "Invalid room-message recipient block") and RoomMessage_UnknownRoomId_IsRejected; suite 190 passed. 127 done 2026-11-30, branch mm-e0: no response; every inbound 127 pushes 127 (v1, 0xFF) to every member with the room's 48 random key bytes + (32-char id, Base64 [server-seen ip:port, local addresses]) pairs; old BuildMesh removed. ConnectionRoomCoordinatorTests.StartP2PSync_* and harness PlayersMode_StartP2PSync_PushesEveryMembersAddressesToEveryMember (red before: no push); suite 194 passed. 103 done 2026-11-30, branch mm-e0: 103 is RoomBroadcast (not RegisterMemberId): [reliable][room id, no length][message] -> 103 push (v1, 0xFF, sender's reliable flag) of U32(len)+message to every other member, no response. RoomBroadcast_LiveRoomId_PushesTheMessageToTheOtherMembers (red before: "Invalid member-ID registration") and RoomBroadcast_UnknownRoomId_IsRejected; suite 196 passed. Partly done 2026-11-30: 19/24 (and cmd 11) still use 18-char uids and the 52-char room id
  - [x] Heartbeat (cmd 1) reads bytes 0-7 as the client's clock and stores the client's addresses - done 2026-11-30, branch mm-e0. The old `A0 01 00 00` marker check never matched the live clock (`A2 01 00 00` since 21 Nov), so no address was stored. Now: local addresses from the text list after the time + the server-seen `ip:port` (the reply text) go to the connection room for the 127 push; the reply echoes the 8 time bytes. Harness test PlayersMode_Heartbeat_StoresTheServerSeenAndLocalAddresses (red before: reply echoed `A0`, not `A2`); suite 191 passed. Research log E0 entry, "P2P bootstrap"
- [x] E1 2 humans, no bots, through the casual queue on 2 VMs over Tailscale: a match played to its end, results on both, requeue - 3 in a row (bots dropped from E1: decision 2026-11-30) - done 2026-12-07, branch mm-e1 (deployed build de8b834): runs `20261207-074523`, `20261207-080957`, `20261207-083434` in `F:\sandbox\runs`, every rung passed; the second match also started for both clients in each
  (real-client checks from B's final review: client accepts 12105 battleRoomId differing from its 13017 battleRoomId; how the client reacts to 12116; the 1.5 s / 1 s match-found delays)
  - Real-client checks from C's final review (`.superpowers/sdd/2026-11-30-connection-room/final-review.md`, I1; all provisional rulings):
    - the client accepts the 22104 SDP push (alternative: a 12102 re-push), including the `"` escaping of the forwarded `sdpData`;
    - what the non-host's 22001 body really contains (`connectionRoomId`; the server accepts either id);
    - what 23002 `{status:0}` and 22005 `isBattleFinished` mean to the client;
    - what happens to a 22005 sent after the player's own RoomLeave (cmd 102): log whether any arrives (review M1);
    - whether a re-attach (losing the stored SDP and the finished flag) happens live;
    - cmd 103 / 127 left unanswered: does the client wait for them;
    - failure signal: server log line `no match or room, single-player answer` for a matched player = room lookup missed, the client got a solo 22100;
    - watch item: a player stuck on "establishing connection" because another human never attached or dropped (fixed, see C5).
  - Found on the way (2026-12-07, research "2026-12-07 - E1"):
    - [x] failed HTTP requests were logged as 200 - f0962e1
    - [x] only the first member's battle was started on the server - 98f4e98
    - [x] error 320422601 after the match: 13001 without the room's data - f665c23
    - [x] INVALID BATTLE: empty score list in the `battle/result` reply - 773cfe6
    - [x] NETWORK CONNECTION ERROR for the Raider after the match: our answer was faster than the game closes its old connection - de8b834; 4 of 4 full matches without it (2 of 2 with it before)
    - [x] E2 cancelling matchmaking hung on "Connecting...": the game also waits for a 12116 for its own room, and crashed on our member list (plain ids instead of `{userId}` objects) - done 2026-12-07, b8a111d + be7a3eb, live 3/3 Raider, 2/2 Survivor, `F:\sandbox\runs\probe-cancel2`
    - [ ] E8 one player leaves a found match before the battle: the others got a 12116, which the game ignores for another room, and were no longer queued. Server side done 2026-12-07, d197835 (with C5): they get 12123 and stay queued (`MatchDropoutTests`). Open: live check with a player who quits normally; so far only killed games were tried
    - [ ] E10 after a lost match the waiting player's screen keeps the old player count (2/8) until the next 12102
    - [x] E3 real scores from the counts the game sends (`BattleScore`; needs the setting `Breaker:BattleResultKey`) - done 2026-12-07, 75dfc5d: 3 official Survivor results reproduced exactly; live 3/3 full matches (20261207-114027, 2x 20261207-151024), in the first one the medals on both result screens were compared and match the points (`F:\sandbox\runs\scores-live`). The automated players only earn result, move, alive and evolution points. Raider points: from the game's table and one official list, no official Raider counts to compare
    - [ ] E9 match rewards: XP, level, Zeny and season pass in the `battle/result` reply are still fixed values, nothing is saved
    - [ ] E4 the server keeps resending to matching sessions whose client is gone
    - [ ] E5 the lobby's news image answers 500 (image missing from our build output)
    - [ ] E6 the game crashes in `ucrtbase.dll` when the harness closes it with Alt+F4 (every full run so far; the results are in by then)
    - [x] E7 `AccountTokenSecret_ServersStartingTogether_ShareOneSecret` failed at random: two servers starting together on Linux could each keep their own secret - done 2026-12-07, a1cb5f7 (lock file; the test repeats the race 50 times)

## F. MVP: 4 humans, no bots

- [ ] F1 4 humans (1 Raider + 3 Survivors, no bots) with other players on their own PCs over Tailscale (MVP testing; needs G5 onboarding): same check as E1, 3 in a row - changed 2026-11-30 (project lead)
- [ ] F2 In-match P2P ports and transport identified; tailnet player-to-player rule narrowed to them
- [ ] F3 One full 4-human match with real people (project lead + up to 3 testers on their own PCs over Tailscale) - MVP sign-off; needs G5 (decision 2026-11-30)

## G. 1.0: up to 8 humans

- [ ] G1 8 humans in the normal format (1 Raider + 7 Survivors), any mix by setting
- [ ] G2 Login check (F-07): a player can only act as their own SteamID
- [ ] G3 Lobby/P2P packets signed with a per-session secret
- [ ] G4 1-hour soak: no growth in sessions, rooms or memory
- [ ] G5 Outside testers onboarded (group `breakers-testers`, game ports only) - pulled ahead of F3 (decision 2026-11-30). README "Join a play test" 2026-12-07. First outside tester 2026-12-07: own PC over Tailscale, two full matches with real scores, each side Raider once (run 20261207-211956-playtest-match1)
  - [ ] G5b Self-hosting on your own PC and tailnet: guide `docs/self-hosting.md`, double-click files in `selfhost\` (setup, start, join, undo, restore saves) - written 2026-12-07, branch self-host-guide. Checked on a test VM: setup (also without .NET installed), wrong input, UAC No/Yes as a normal user, server switch keeps the SteamID per server, undo, restore; `dotnet run` server reached from a second machine (TCP 5000, STUN); the real game logs in. Open: a full match set up only with these scripts, on normal PCs; `selfhost/tailscale-policy.hujson` not yet saved in a real tailnet
  - [x] G5a done 2026-11-30 (`steam_api64\SaveGuard.cpp`): every start backs up SaveGames (newest 10, `save_backup`/`save_backup_keep`); a `steamid` that is a Steam account on the PC (HKCU Valve\Steam\Users, ActiveUser, loginusers.vdf) fails with a fatal log error and exits the game (code 3) before it reads a save (no dialog or note: project lead 2026-11-30). Live in the VMs: refusal by registry key and by loginusers.vdf (game gone in 0.5 s, save not opened); normal start backs up 7-11 MB; players-duo pass with the guard (run 20261130-182610). Original task: Save safety before testers play on their own PCs: the DLL copies the SaveGames folder aside at startup (dated, kept N copies) and refuses to start when `steamid` is the PC's real Steam account (if detectable, e.g. Steam's loginusers.vdf); README warns never to use a real SteamID and to back up saves (README done 2026-11-30) - new 2026-11-30 (user: "if someone else runs this on their Steam game, could it break?")

## H. Harness additions

- [x] H0 Launcher straight into the casual queue; unattended test accounts; stuck detection (OCR errors, login loops, frozen screens); scenario ladders + ledger; skills - done 2026-11-29, tooling 096f3b4 / 97bfc6a / 04de6be
- [ ] H1 `-Scenario casual-mixed -Humans N -Bots M`: N real clients across VMs; checks every client saw the same match, host and bots
- [ ] H2 Trace profiles: a scenario names functions to trace (Frida or DLL hooks); output saved with the run
- [ ] H3 Build check: record game build + DLL hash per run; hooks refuse addresses from another build
- [ ] H4 pktmon capture per VM for P2P rungs; P2P rung = packets both ways between every pair of players
- [ ] H5 `-Scenario protocol` runs the 2/4/8-client tests as separate rungs
- [x] H6 In-match input loop for automated clients (move/jump on a timer) so they aren't idle; first find what `ProtocolRequestCasualReportAFK` does and make the server accept it without kicking - needed for E1 (decision 2026-11-30) - done 2026-12-07, `harness.ps1 -Scenario players-duo -FullMatch`, 0 x 22003 in the three E1 runs. The game itself removes an idle player after about 2 minutes; the server's answer does not prevent it

## Done log

| Date | What | Evidence |
| --- | --- | --- |
| 2026-11-29 | Game + server running only inside the AppSandbox VM, no Steam account | tooling 7346b01 |
| 2026-11-29 | Protocol harness (M2a), bots-mode flow | 52e5a95 |
| 2026-11-29 | Launcher straight into the queue; accounts test1/2/3/5 (test4 burned: privacy declined) | tooling 096f3b4 |
| 2026-11-29 | Research log: 1603 = no Raider (host); first-launch flow; privacy decline burns a SteamID | 1cd7531 |
| 2026-11-29 | Roadmap rewritten for MVP/1.0; RE toolset decided | roadmap doc |
| 2026-11-30 | First real two-player match (vm1 Raider + server, vm2 Survivor, Tailscale, no bots), players-duo 3/3 | mm-e0 e67e676, run 20261130-155623 |
| 2026-11-30 | Merged mm-e0 + mm-b8c5 (B8) into matchmaking-new, tooling players-duo into its matchmaking-new; 199 tests (3 uncached runs), players-duo pass on the merged build | run 20261130-163844 |
| 2026-11-30 | PR #8 opened into main (DB-Breakers-Legacy/Breaker-Server): one squashed commit of matchmaking-new after a secrets/correctness review; CI build-and-test passed | PR #8 |
| 2026-11-30 | PR review fixes: UDP game messages must claim the user the session keys were issued to (I3); ids/data/hex redacted in logs unless BREAKER_LOG_SENSITIVE=1 (I2); recipient-length overflow (M1). 201 tests; live players-duo pass with all 4 sessions bound | run 20261130-171616 |
| 2026-12-07 | E1: two automated clients play a full match, both see results, both queue again and start a second match, 3/3 | mm-e1 de8b834, runs 20261207-074523, -080957, -083434 |
