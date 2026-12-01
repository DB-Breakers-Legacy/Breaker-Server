# Milestone B: real-player queue (server) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** With `Breaker:CasualMatchmaking = "players"`, N synthetic clients speaking the live message format queue in the casual room and all reach match found (12105) and the connection-room handout (12119) for one shared match, with exactly one Raider.

**Architecture:** Players mode stops using `CsmsCodec` for the 12000 family. It parses requests with `GameMessage` and frames every reply and push with `GameMessage.Reply`, exactly as bots mode does. `MatchmakingCoordinator` keeps its public API (`Handle(CsmsPacket)` and the binding/battle methods used by `ApiEndpoints` and `ConnectionRoomCoordinator`). It owns shared state only (queue, rooms, groups, roles) and returns `OutgoingCsms` items carrying JSON plus an optional delay. `DiarkisUdpService` turns them into frames for each target's session. The 22000 connection-room family keeps `CsmsCodec` (milestone C).

**Tech Stack:** C# / .NET 10, xUnit, BreakerServer `ProtocolTests` (fake UDP game clients in `ProtocolTests/Harness`). Builds and tests run only in Docker (the host has no `dotnet`).

**Spec:** Roadmap doc "Breakers Revived: matchmaking roadmap (MVP and 1.0)", https://claude.ai/artifact/KZViPgR43jnmqAfHhtkEVB: the milestone B row, the server settings table and the host rule under "Goal", plus the old M2b section (requirements and the live-rules table). Evidence for the live rules: `docs/new-matchmaking-research.md` (2026-11-29 entry). Task tracker: `docs/matchmaking-plan.md`.

## Global Constraints

- **Spec precedence:** the current roadmap (milestone B row and settings table) wins over old M2b. The settings are `MatchSize`, `MinHumans`, `FillWithBots` and `FillAfterSeconds`; there is no `RequiredPlayers`. Old M2b's "players mode adds no bots" is superseded by "Bots in real-player matches: yes, configurable".
- **One wire format:** players-mode 12xxx replies and pushes are built with `GameMessage.Reply(replyId, json)` and sent with `SendDatAsync(udp, target, CmdCasualRoom, version, 0x01, frame, ct)`, the same calls bots mode uses.
- **Live rules (roadmap M2b table, verbatim):**
  - The reply header echoes the request serial at byte 46, and the header carries the app version.
  - Member lists: one member per message, `total` = page count, `serial` = page number. One 8-member message (4,410 bytes) dropped the client (330000104).
  - `userData` is a JSON object; `desiredStageId` is a string (`"unselected"`, `"1000"`).
  - Casual roles: 10 = Raider, 11 = Survivor. Exactly one Raider; honour `desiredRole` where possible. The Raider hosts the match; with no Raider in the role list the client fails with 320001603.
  - Match found (12105) comes after a short delay, after 13017 and 12118. An immediate 12105 left the client loading forever.
  - The 12102 battle roster lists every user in the role list, or the client fails with 1620.
  - 12120 (can open) is re-sent after 12005 so start isn't hidden; members need `able_rematch: true`.
  - 12119 goes to every member with the session listener's host and port (`UdpHost`, `UdpSessionPort`).
- **Settings (roadmap table):** `MatchSize` = slots per match, default 8, valid 1–8. `MinHumans` = humans to wait for before a match can form, default 1, valid 1–`MatchSize`. `FillWithBots` = fill empty slots with bots, default `false` (host-only bots are milestone D). `FillAfterSeconds` = wait for more humans before filling, default 30, valid ≥ 0. Validated at start-up.
- **Host rule (roadmap):** one host per match, chosen deterministically: the human Raider if there is one, otherwise the first human. Every client must agree on it.
- **Bots mode stays unchanged:** every existing bots-mode and practice test passes unmodified.
- **Every request in the casual flow gets a reply.** An unknown ID is logged and captured; it never throws away the session.
- **Build/test command** (the only way to run tests; about 20 s; a failing test fails the build):
  `powershell -NoProfile -File <tooling repo>\build\Build-Breakers.ps1 -Repo "<worktree>" -WorkingTree -Component server -NoRuntimeImage`
  Pass: the output ends with `Passed!  - Failed:     0`. Fail: the script throws `docker build failed`; read the `Full log:` file it names (search for `Failed BreakerServer` and `Error Message`). Baseline on 69627c4: 114 passed, 1 skipped.
- **Commits:** `git -c user.name=local -c user.email=local@localhost commit ...`. Before each commit run `. <tooling repo>\config.ps1; Assert-RepoConfigSafe "<worktree>"` in PowerShell. Never add `db.sqlite3`. Never push. One task = one fix = one commit, with the tracker edit (`docs/matchmaking-plan.md`) in the same commit.
- **Tracker edits** follow the rules at the top of `docs/matchmaking-plan.md`: `- [x]` plus ` - done YYYY-MM-DD, <test name>`. The commit hash is not known before committing, so cite the test name. The controller, not the implementer, updates the roadmap doc's Status section.
- **Not in this plan:** B5 (research on the real client: how bots appear in a mixed match) and H5 (`vm\harness.ps1` rungs, tooling repo).

## Review Focus

1. **Two clients interleaving requests:** a push to player B must use B's own header (user id, serial of B's last request), not the header of the request that triggered it. Test: Task B2b `PlayersMode_TwoClients_ReachTheSameMatch` checks each client's 12105 header user id.
2. **Disconnect (FIN) while queued:** `session.UserId` must be set on the new GameMessage path, or `RemoveSession` silently does nothing. Test: Task B6b `PlayersMode_FinWhileQueued_LeavesNoState`.
3. **Requeue by the same user** (a new 12000 after a match or a cancel) leaves one entry, not two. Test: Task B6b `RequeueAfterCancel_LeavesOnePlayer`.
4. **Delayed sends after the target session is gone:** the scheduled 12105/12119 to a session closed in the meantime must be skipped without an exception escaping the task. Test: Task B2b `DelayedPushToClosedSession_IsSkipped`.
5. **A queued player waits longer than the 2-minute queue lifetime** with no new requests (MatchSize 8, few players online). The player must stay queued while the session is alive. Test: Task B6b `QueuedPlayerWithLiveSession_IsNotExpired`.

---

### Task B2a: Players mode answers one client's queue flow on the live frame

Covers tracker B2 (first part) and B1 (harness parameters). Today the very first request fails: `[client1] stage 'room create': no message 13000 within 5 s. Received so far: (nothing)`, because `ProcessCsmsAsync` uses `CsmsCodec.Parse` on the live frame.

**Files:**
- Modify: `BreakerServer/BreakerServer/Network/DiarkisUdpService.cs` (players branch of `HandleSecureCommandAsync`, ~lines 384-390; new method `HandleCasualPlayersAsync`; `Session` gains `LastCasualRequest`)
- Modify: `BreakerServer/BreakerServer/Services/MatchmakingCoordinator.cs` (`Create`, `UpdatePreferences`, `UpdateMember`, `Complete`, `RoomRoster`, `Member`, `Player.UserData`)
- Modify: `BreakerServer/ProtocolTests/Harness/CasualMatchmakingHarnessTests.cs` (`HarnessServer.StartAsync` signature, new test)
- Modify: `BreakerServer/ProtocolTests/Harness/GameClient.cs` (`LastSerial`)
- Modify (rewrite to the live frame, keep what each test proves): `BreakerServer/ProtocolTests/DiarkisUdpServiceTests.cs` `MatchmakingCreateEmitsPushResponseAndQueueKeepalive`; `BreakerServer/ProtocolTests/MatchmakingCoordinatorTests.cs` (assertions on 12120 order, paging and `userData`)
- Modify: `docs/matchmaking-plan.md`

**Interfaces:**
- Produces: `HarnessServer.StartAsync(string casualMatchmaking, Action<BreakerOptions>? configure = null)`. `configure` runs on the options before the service and coordinator are built.
- Produces: `GameClient.LastSerial` (`uint`), the serial of the last request sent.
- Produces: `Session.LastCasualRequest` (`GameMessage?`), the target's latest 12xxx request. Every frame to a target is `target.LastCasualRequest.Reply(id, json)`; a target with none is skipped and logged.
- Produces: the coordinator member layout `{userId, userData: {userName, userRank, userRivalRank, desiredRole, desiredStageId (string), platform: 3}, sdpData (string)}`. It is identical to bots mode's `SendPracticeMembersAsync`.
- Consumes: `CsmsPacket(UserId, Platform, SubId, TitleCode, Data, IsPush)`. The service builds it from the `GameMessage` as `new CsmsPacket(msg.UserId, 3, (uint)msg.Id, "025348", msg.Data, false)`, so the coordinator API stays unchanged.

- [ ] **Step 1: Write the failing test** in `CasualMatchmakingHarnessTests`:

```csharp
[Fact]
public async Task PlayersMode_OneClient_QueuesOnTheLiveFormat()
{
    await using var server = await HarnessServer.StartAsync("players");
    using var client = await server.ConnectAsync("client1", 1);

    await client.SendAsync(12000, CasualFlow.CreateBody(client));
    var created = await client.ExpectAsync(13000, "room create");
    Assert.Equal(client.LastSerial, created.Serial);                 // serial echo
    Assert.IsType<JsonObject>(created.Data["roomData"]);

    await client.SendAsync(12012, new JsonObject { ["desiredRole"] = 11, ["desiredStageId"] = "unselected" });
    Assert.Equal(client.LastSerial, (await client.ExpectAsync(13012, "role request")).Serial);
    var page = await client.ExpectAsync(12101, "member list");
    Assert.Equal(1, (int?)page.Data["serial"]);
    Assert.Equal(1, (int?)page.Data["total"]);
    var member = Assert.Single(page.Data["roomMemberList"]!.AsArray())!;
    Assert.IsType<JsonObject>(member["userData"]);
    Assert.Equal("unselected", (string?)member["userData"]!["desiredStageId"]);
    Assert.Equal(11, (int?)member["userData"]!["desiredRole"]);

    await client.SendAsync(12005, new JsonObject { ["sdpData"] = CasualFlow.Sdp(client, ableRematch: true) });
    await client.ExpectAsync(13005, "member data set");
    await client.ExpectAsync(12120, "room can open");
    var ids = client.Received.Select(r => r.Id).ToList();
    Assert.True(ids.IndexOf(12120) > ids.IndexOf(13005), $"12120 before 13005: {client.Describe()}");

    var roomId = (string?)created.Data["roomId"];
    await client.SendAsync(12017, new JsonObject { ["roomId"] = roomId });
    await client.ExpectAsync(13017, "begin matchmaking");
    await client.ExpectAsync(12118, "room opened");
}
```

- [ ] **Step 2: Run the build/test command; verify it fails**
Expected: `PlayersMode_OneClient_QueuesOnTheLiveFormat` fails with `stage 'room create': no message 13000`.

- [ ] **Step 3: Route 12000-family requests in players mode to `HandleCasualPlayersAsync(UdpClient udp, Session session, byte version, byte[] plaintext, CancellationToken ct)`.** The method calls `CaptureCommand`, parses with `GameMessage.Parse`, sets `session.UserId = msg.UserId`, `session.Platform = 3` and `session.LastCasualRequest = msg`. It then calls `coordinator.Handle(...)` and sends each `OutgoingCsms` to every session from `SessionsOf(TargetUserId)`. Unreadable frames are logged and dropped, as in `HandlePracticeRoomAsync`. The coordinator's `InvalidDataException` is logged and never rethrown.

- [ ] **Step 4: Put the coordinator output in live order and shape:**
  - 12000 → 13000 `{status:0, roomId, roomKey:"0000", roomData:{gameRule}, rivalBot:1, normalRule:1, coolDown:1}` (the bots-mode body); no 12120.
  - 12012 → 13012 `{status:0}`, then 12101 pages. `desiredRole` is stored as sent (int), `desiredStageId` as a string.
  - 12005 → 13005, 12101 pages, then 12120 `{roomId}`.
  - 12017 → 13017 `{status:0, battleRoomId}`, 12118 `{roomId}`, then 12102 pages listing only this player's party, with that `battleRoomId` (the search screen, as in bots mode).

  Pages: one member per message; `total` = member count; `serial` = 1-based page number. The shared `_serial` counter goes away.

- [ ] **Step 5: Add `GameClient.LastSerial` and the `configure` parameter of `HarnessServer.StartAsync`.** Rewrite `MatchmakingCreateEmitsPushResponseAndQueueKeepalive` to send a live frame (build it like `GameClient.BuildRequest`) and to expect 13000 first. Update `MatchmakingCoordinatorTests` to the new order and shapes; each test keeps its original purpose.

- [ ] **Step 6: Run the build/test command; verify it passes**
Expected: `Passed!  - Failed:     0`, 115 passed, 1 skipped (the two-client test).

- [ ] **Step 7: Tracker:** append ` - in progress (2026-11-29)` to B1 and B2 in `docs/matchmaking-plan.md`; set milestone B's status row to `in progress`.

- [ ] **Step 8: Commit**
```bash
git add BreakerServer docs/matchmaking-plan.md
git -c user.name=local -c user.email=local@localhost commit -m "Players mode: casual 12xxx on the live GameMessage frame (serial echo, paged 12101, userData object, 12120 after 12005)"
```

---

### Task B3: Matchmaking settings and the match-forming rule

Tracker B3. Replaces `const RequiredPlayers = 8`.

**Files:**
- Modify: `BreakerServer/BreakerServer/Configuration/BreakerOptions.cs`
- Modify: `BreakerServer/BreakerServer/Program.cs` (validation next to the `CasualMatchmaking` check)
- Modify: `BreakerServer/BreakerServer/appsettings.json` (the four keys with their defaults)
- Modify: `BreakerServer/BreakerServer/Services/MatchmakingCoordinator.cs` (`Complete`, new `Tick`, `Player.QueuedAt`)
- Modify: `BreakerServer/BreakerServer/Network/DiarkisUdpService.cs` (call `Tick` from `RetransmitLoopAsync`)
- Test: `BreakerServer/ProtocolTests/MatchmakingCoordinatorTests.cs`, `BreakerServer/ProtocolTests/ApiIntegrationTests.cs` (validation)
- Modify: `README.md` (players-mode section near line 91), `docs/matchmaking-plan.md`

**Interfaces:**
- Produces on `BreakerOptions`: `int MatchSize = 8`, `int MinHumans = 1`, `bool FillWithBots = false`, `double FillAfterSeconds = 30`.
- Produces: `public IReadOnlyList<OutgoingCsms> MatchmakingCoordinator.Tick(DateTimeOffset now)` returns the match-found messages for any group formed by the fill timer. The service calls it where it calls `Expire(now)`: it collects the result under `_gate` and sends it after leaving the lock.
- Produces: an internal match-formation step used by both `Complete` and `Tick`. Later tasks change the content of the match-found messages, not when a match forms.
- Rule (queue = players who sent 12017 and are not in a group, oldest `QueuedAt` first):
  1. If queue count ≥ `MatchSize`, form a match from the first `MatchSize`.
  2. Otherwise, if `FillWithBots` is on, queue count ≥ `MinHumans`, and `now - oldest.QueuedAt ≥ FillAfterSeconds`, form a match from the whole queue, with bot count = `MatchSize` − humans.
  3. Otherwise, wait.
- Bot members (ruling, to be checked by B5 on the real client): bots appear only as members in the 12102 battle roster, never in the 12105 role list. Bots mode does the same; with bots in the role list the client waited for their connection data on 2026-11-11. Layout: bots-mode `TrialBots(…, casual: true)` members, user id `BOT{i:D29}`, role 11.

- [ ] **Step 1: Write the failing tests** in `MatchmakingCoordinatorTests`:
  - `MatchFormsWhenMatchSizeHumansQueue`: with `MatchSize = 2`, the first 12017 returns no 12105 and the second returns a 12105 for both users.
  - `FillWithBotsFormsAfterFillAfterSeconds`: with `MatchSize = 8, MinHumans = 2, FillWithBots = true, FillAfterSeconds = 30`, after two 12017s `Tick(UtcNow + 29 s)` returns nothing. `Tick(UtcNow + 31 s)` returns 12105 for both. The 12102 messages to user a list 8 distinct user ids across their `roomMemberList` arrays, 6 of them `BOT…`; this check does not depend on paging.
  - `NoFillWhenBotsOff`: with `MatchSize = 8, FillWithBots = false`, `Tick(UtcNow + 1 h)` after two 12017s returns nothing.
  - `MinHumansBlocksFill`: with `MinHumans = 3, FillWithBots = true, FillAfterSeconds = 0`, two queued players give `Tick` no match.

  In `ApiIntegrationTests`, `InvalidMatchSettingsFailAtStartup` is a `[Theory]` over `Breaker:MatchSize=0`, `=9`, `Breaker:MinHumans=9` (with MatchSize 8) and `Breaker:FillAfterSeconds=-1`. Each one, set through `BreakerApiFactory.ExtraSettings`, makes `CreateClient()` throw `OptionsValidationException`.

- [ ] **Step 2: Run the build/test command; verify it fails** (the tests do not compile: no `MatchSize` / `Tick`).

- [ ] **Step 3: Implement the options, the validation** (message: `Breaker:MatchSize must be 1-8, Breaker:MinHumans 1-MatchSize, Breaker:FillAfterSeconds >= 0.`), **`QueuedAt` (set at 12017), the rule and `Tick`.** Hook `Tick` into `RetransmitLoopAsync`.

- [ ] **Step 4: Run the build/test command; verify it passes.** Existing tests that queue 8 players with the default `MatchSize` keep passing unchanged.

- [ ] **Step 5: README:** under the players-mode paragraph, add a table of the four settings (meaning, default, valid range). Add the two-player test setup `Breaker__MatchSize=2`, the env-var form used in the existing README text.

- [ ] **Step 6: Tracker:** tick B3 ` - done 2026-11-29, MatchmakingCoordinatorTests.FillWithBotsFormsAfterFillAfterSeconds`.

- [ ] **Step 7: Commit** `"Matchmaking settings MatchSize/MinHumans/FillWithBots/FillAfterSeconds and the match-forming rule"`.

---

### Task B2b: Match found on the live rules (two clients reach the same match)

Tracker B2 (completes it) and B1 (un-skip).

**Files:**
- Modify: `BreakerServer/BreakerServer/Services/MatchmakingCoordinator.cs` (`MatchFound`, `MatchGroup`, `OutgoingCsms`)
- Modify: `BreakerServer/BreakerServer/Network/DiarkisUdpService.cs` (delayed dispatch in `HandleCasualPlayersAsync` and the `Tick` dispatch)
- Modify: `BreakerServer/ProtocolTests/Harness/CasualMatchmakingHarnessTests.cs`, `BreakerServer/ProtocolTests/MatchmakingCoordinatorTests.cs` (`EightPlayersProduceRolesFinalRostersAndOneConnectionBinding`: new roles and paging)
- Modify: `docs/matchmaking-plan.md`

**Interfaces:**
- Produces: `public sealed record OutgoingCsms(string TargetUserId, ushort TargetPlatform, uint SubId, string Data, bool Push, TimeSpan Delay = default)`. `Delay` is the wait before this message, counted from the previous message in the same list. The service sends the items up to the first nonzero `Delay` at once, and the rest in order on a background task (`Task.Run`) that catches and logs every exception. A target with no live session at send time is skipped.
- Produces: `MatchGroup.BattleRoomId` (one per match = the first-queued member's search `battleRoomId`) and `MatchGroup.ConnectionRoomId`, shared by every member.
- Match-found sequence for each member, in this order:
  1. 12102 pages: `{battleRoomId: group id, roomOwnerUserId: host, roomMemberList: [one member], total, serial}`. They list every human in the role list plus the bot members from Task B3.
  2. 12105 with `Delay = 1.5 s` (the delay practice used live): `{roleList, battleRoomId: group id, stageId, rivalPriorityPoint: 0, patrollerPriorityPoint: 0}`. `roleList` = `[{userId, role}]` for humans only. Role = 10 if `desiredRole % 10 == 0`, else 11. `stageId` = the host's `desiredStageId`, with `"unselected"` mapped to `"1000"`.
  3. 12119 with `Delay = 1 s`: `{connectionRoomId: group id, serverIp: UdpHost, serverPort: UdpSessionPort}`.
- Host in this task = the member with role 10, or else the first-queued member. Task B4 makes it exactly one Raider.

- [ ] **Step 1: Write the failing tests.** Add `string UserId` (the header's user id) to `GameReply`, filled from `GameMessage.UserId` in `GameClient.ReceiveOneAsync`. Un-skip `PlayersMode_TwoClients_ReachTheSameMatch`. Start it with `StartAsync("players", o => o.MatchSize = 2)` and add these assertions:
  - each client's 12105 header `UserId` is that client's own user id (Review Focus 1);
  - each `12105.Data["battleRoomId"]` is equal for a and b;
  - each client's role list is `[{a.UserId, 10}, {b.UserId, 11}]` in any order;
  - every 12105 arrives after that client's 12118 (`Received` index);
  - each client got 12102 pages with `total == 2` listing both user ids;
  - `connectionRoomId` is equal; `serverPort == server.Options.UdpSessionPort`.

  Add `DelayedPushToClosedSession_IsSkipped` (harness). With `MatchSize = 2`, client b sends `FinAsync()` right after its 12017. Client a still gets 13017/12118. After 4 s the server is still serving: a fresh client3 completes `CasualFlow.QueueAsync`.

- [ ] **Step 2: Run the build/test command; verify it fails** (stage `match found` or the role assertion).

- [ ] **Step 3: Implement the group battle room, the sequence and the delayed dispatch.**

- [ ] **Step 4: Run the build/test command; verify it passes**, the bots-mode harness tests included.

- [ ] **Step 5: Tracker:** tick B1 ` - done 2026-11-29, PlayersMode_TwoClients_ReachTheSameMatch` and B2 ` - done 2026-11-29, PlayersMode_TwoClients_ReachTheSameMatch`.

- [ ] **Step 6: Commit** `"Players mode: match found on the live rules (12102 roster pages, delayed 12105 with 10/11 roles, shared battle and connection room)"`.

---

### Task B4: Exactly one Raider, deterministic host

Tracker B4.

**Files:**
- Modify: `BreakerServer/BreakerServer/Services/MatchmakingCoordinator.cs` (role assignment in match formation)
- Test: `BreakerServer/ProtocolTests/MatchmakingCoordinatorTests.cs`, `BreakerServer/ProtocolTests/Harness/CasualMatchmakingHarnessTests.cs`
- Modify: `docs/matchmaking-plan.md`

**Interfaces:**
- Consumes: the match-found sequence from Task B2b (only the roles and `roomOwnerUserId` change).
- Rule: the Raider (role 10) = the first-queued human whose `desiredRole % 10 == 0`; if none wants Raider, the first-queued human. Every other human gets 11. Host = the Raider. 12102's `roomOwnerUserId` = the host. The server logs `Casual match <battleRoomId>: host <userId>, humans <n>, bots <m>`.
- Ruling, to revisit in B5/D2: with no human wanting Raider, a human is made Raider rather than a bot, because a role list with no Raider fails with 320001603 and bots are not in the role list. Cost if wrong: a player who chose Survivor plays Raider.

- [ ] **Step 1: Write the failing tests.** `RoleList_HasExactlyOneRaider` is a `[Theory]` over desired roles (queue order) `{10,10}`, `{11,11}`, `{11,10}` and `{10,11,11,10}`, with `MatchSize` = that count. Expected Raider index: 0, 0, 1 and 0. In every case every member's 12105 has an identical `roleList` with exactly one role-10 entry, and 12102 `roomOwnerUserId` = that user. In the harness, `PlayersMode_BothWantRaider_FirstQueuedHosts` uses two clients that both send `desiredRole` 10: both see client1 as the only role 10.

- [ ] **Step 2: Run the build/test command; verify it fails** (two Raiders, or none, for the first cases).

- [ ] **Step 3: Implement the rule.**

- [ ] **Step 4: Run the build/test command; verify it passes.**

- [ ] **Step 5: Tracker:** tick B4 ` - done 2026-11-29, RoleList_HasExactlyOneRaider`.

- [ ] **Step 6: Commit** `"Players mode: exactly one Raider per match, first-queued Raider hosts"`.

---

### Task B6a: Every casual request gets a reply

Tracker B6 (first part). IDs from the decomp (`Work\dbz-decomp\rebuilt_functions`): 12001 RoomJoin, 12002 RoomLeave, 12004 RoomMemberDataGet, 12005 MemberDataSet, 12006 RoomDataGet, 12008 RoomOwnerGet, 12011 RoomMemberKickout, 12012 RoleRequest, 12017 RoomOpen (begin matchmaking), 12026 RoomCancelMatching. 12002 and 12026 are Task B6b.

**Files:**
- Modify: `BreakerServer/BreakerServer/Services/MatchmakingCoordinator.cs` (`Handle` switch)
- Test: `BreakerServer/ProtocolTests/Harness/CasualMatchmakingHarnessTests.cs`
- Modify: `docs/matchmaking-plan.md`

**Interfaces:**
- Replies (the field shapes come from bots mode, which the real client accepted):
  - 12004 → 13004 `{status:0}`, then the room's 12101 pages to the requester.
  - 12006 → 13006 `{status:0, roomData:{gameRule:0}}`.
  - 12008 → 13008 `{status:0, roomId, roomOwnerUserId}`.
  - 12011 → 13011 `{status:0}`. Party kick is out of scope: log it and change no state.
  - 12001 → 13001 on the live frame (the existing `Join` logic).
  - Any other 12000–12099 id → `{status:0}` at id + 1000, logged as `Casual players: unhandled request <id>` and captured, as bots mode does.
  - A request from a user with no room (where `RequiredPlayer` throws today) → `{status:0}` at id + 1000 plus a warning log; the session is kept.

- [ ] **Step 1: Write the failing test** `PlayersMode_EveryCasualRequestIsAnswered` (`[Theory]` over 12004, 12006, 12008, 12011 and 12099). After `CasualFlow.QueueAsync`, send the id with body `{"roomId": <roomId>}` and expect id + 1000 with `status == 0`. For 12006, also assert that `roomData` is an object. Then send 12004 and expect a 12101.

- [ ] **Step 2: Run the build/test command; verify it fails** (no 13004 etc.).

- [ ] **Step 3: Implement the replies.**

- [ ] **Step 4: Run the build/test command; verify it passes.**

- [ ] **Step 5: Tracker:** append ` - in progress (2026-11-29)` to B6.

- [ ] **Step 6: Commit** `"Players mode: every casual request (12001-12099) gets a reply; unknown ids logged, session kept"`.

---

### Task B6b: Leave, cancel, disconnect and timeout leave no state; the others are told

Tracker B6 (completes it).

**Files:**
- Modify: `BreakerServer/BreakerServer/Services/MatchmakingCoordinator.cs` (`RemoveSession`, `Expire`, new `Touch`, 12002 and 12026 handlers)
- Modify: `BreakerServer/BreakerServer/Network/DiarkisUdpService.cs` (FIN and idle-timeout paths dispatch the messages `RemoveSession` returns; call `Touch` for every datagram from a session with a `UserId`)
- Test: `BreakerServer/ProtocolTests/MatchmakingCoordinatorTests.cs`, `BreakerServer/ProtocolTests/Harness/CasualMatchmakingHarnessTests.cs`
- Modify: `docs/matchmaking-plan.md`

**Interfaces:**
- Produces: `public IReadOnlyList<OutgoingCsms> RemoveSession(string? userId)` (was `void`; callers that ignore the result still compile).
- Produces: `public void Touch(string userId, DateTimeOffset now)`, which sets the player's `LastSeen`.
- Cancel notify 12116 `ProtocolNotifyCasualMatchCancel` (decomp `sub_14055A370`): `{status:0, battleRoomId, cancelPrivateRoomId, cancelPrivateRoomMemberList:[userId…]}`.
- Rules:
  - 12002 RoomLeave → 13002 `{status:0}`; the player leaves room and queue. The remaining party members get 12101 pages.
  - 12026 RoomCancelMatching → 13026 `{status:0}`; the player leaves the queue (no longer counted for a match) and stays in the party room.
  - A player who leaves, cancels, disconnects (FIN), or times out after the group formed but before `StartBattle` for that user dissolves the group. Every remaining member gets 12116 with their group's `battleRoomId`, `cancelPrivateRoomId` = the leaver's party `roomId` and `cancelPrivateRoomMemberList` = `[leaver userId]`. The remaining members go back to "in room, not queued" (they must send 12017 again).
  - `Expire` removes players whose `LastSeen` (updated by requests and `Touch`) is older than 2 minutes.

- [ ] **Step 1: Write the failing tests:**
  - `QueuedPlayerWithLiveSession_IsNotExpired` (coordinator): queue one player; `Touch(user, now + 110 s)`; `Expire(now + 180 s)` leaves `IsQueued(user) == true`; `Expire(now + 400 s)` removes it.
  - `LeaveAfterMatchFound_NotifiesTheOthers` (coordinator): with `MatchSize = 2`, form a match; `RemoveSession(a)` returns a 12116 to b with the fields above; `HasConnectionRoom(b) == false`; `IsQueued(b) == false`; `QueueCount == 0`.
  - `RequeueAfterCancel_LeavesOnePlayer` (coordinator): 12000, 12017, 12026, then 12000 and 12017 again; `PlayerCount == 1`, `QueueCount == 1`.
  - `PlayersMode_FinWhileQueued_LeavesNoState` (harness): after `CasualFlow.QueueAsync`, `FinAsync()`. Expose the coordinator from `HarnessServer` as `Coordinator`; poll it for up to 2 s until `Coordinator.PlayerCount == 0`.
  - `PlayersMode_LeaveRequest_IsAnsweredAndClearsTheQueue` (harness): 12002 → 13002 status 0; then `Coordinator.QueueCount == 0`.

- [ ] **Step 2: Run the build/test command; verify it fails.**

- [ ] **Step 3: Implement the handlers, `Touch`, the new `RemoveSession` and its dispatch.**

- [ ] **Step 4: Run the build/test command; verify it passes.**

- [ ] **Step 5: Tracker:** tick B6 ` - done 2026-11-29, LeaveAfterMatchFound_NotifiesTheOthers`.

- [ ] **Step 6: Commit** `"Players mode: leave/cancel/disconnect/timeout clear queue state; 12116 tells the rest of a formed match"`.

---

### Task B7: 2, 4 and 8 fake clients, plus a mixed match with bots

Tracker B7. This is the milestone-B acceptance test: "2, 4 and 8 fake clients reach match found with one room, one consistent host and the right bot count".

**Files:**
- Modify: `BreakerServer/ProtocolTests/Harness/CasualMatchmakingHarnessTests.cs` (new tests and one shared assertion helper)
- Modify: `docs/matchmaking-plan.md` (tick B7; set milestone B to `done` in the status table)

**Interfaces:**
- Consumes: `HarnessServer.StartAsync(mode, configure)`, `CasualFlow.QueueAsync`, the match-found sequence (B2b) and the role rule (B4).
- Produces: `static void AssertOneMatch(IReadOnlyList<GameClient> clients, IReadOnlyList<GameReply> found, int expectedBots)`. For every client it checks: the same `battleRoomId`; an identical role list with every client's user id and exactly one role 10; 12102 `total == clients.Count + expectedBots`, with the same `roomOwnerUserId` (the role-10 user); the same `connectionRoomId` in 12119.

- [ ] **Step 1: Write the tests** (they should pass if B2a–B6b are right; a failure is a real bug to fix in this task):
  - `PlayersMode_NClients_ReachOneMatch` (`[Theory]`, `InlineData(2)`, `(4)`, `(8)`): `MatchSize = n`. Client 1 wants 10 and the rest want 11. All clients queue concurrently (`Task.WhenAll` over `CasualFlow.QueueAsync`). `AssertOneMatch(..., expectedBots: 0)`.
  - `PlayersMode_TwoHumansSixBots_ReachOneMatch`: `MatchSize = 8, MinHumans = 2, FillWithBots = true, FillAfterSeconds = 1`; two clients; `AssertOneMatch(..., expectedBots: 6)`; 12105 within 15 s.
  - `PlayersMode_NinthPlayer_WaitsForTheNextMatch`: with `MatchSize = 8`, 9 clients queue. Exactly 8 clients get a 12105 (queue order under concurrency is not fixed, so don't assert which 8). The remaining client gets none within 4 s, and `Coordinator.QueueCount == 1`.

- [ ] **Step 2: Run the build/test command.** Expected: pass. If it fails, read the failing stage (the `[clientN] stage '…'` message), fix the cause in the coordinator or service, and add a narrower regression test next to the fix.

- [ ] **Step 3: Tracker:** tick B7 ` - done 2026-11-29, PlayersMode_NClients_ReachOneMatch`; milestone B status → `done (server, synthetic clients; real-client check in E1)`.

- [ ] **Step 4: Commit** `"Protocol harness: 2/4/8-client and 2+6-bot players-mode matches"`.
