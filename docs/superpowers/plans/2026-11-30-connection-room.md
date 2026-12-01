# Milestone C: shared connection room — Implementation Plan (C0 done; C1-C4)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** With `Breaker:CasualMatchmaking = "players"`, the N humans of one match (from milestone B's 12105/12119) attach to one connection room on the session listener and all get 22100 listing everyone. Each player's 22004 SDP reaches every other player. 22002 is recorded as the end-of-match report and 22005 lists every player. After the match, teardown leaves no state and the same players can requeue. Roadmap acceptance: "Harness: N clients through all-joined, SDP exchange, finish and requeue; no state left after teardown." C0 (done) gave the queue and the battle API one user id.

**Architecture:**
- **Decision: players-mode 22xxx moves to the live `GameMessage` frame, as milestone B did for 12xxx. `CsmsCodec` and the redirect leave the 22xxx path.**
- Evidence that the real client sends `GameMessage` frames on 22000, and that `CsmsCodec` can never read them:
  1. Live log, bots-solo run `F:\sandbox\runs\20261129-224706\server.log`, lines 1298-1362. The client was the match host (the DLL makes the survivor host in bots mode).
     - After `battle/get_connection_server_info`, the session listener received cmd 0x55F0 (178 bytes).
     - The bots-mode `HandlePracticeConnectionAsync` parsed it with `GameMessage.Parse`: `id=22000 serial=24 data={"connectionRoomId":"casual000002-battle"}`.
     - It replied 23000 `{"status":0,"diarkisRoomId":"casual000002-battle-conn"}` and pushed 22100. The log line says "42100" because the string is hard-coded; the id sent is `cb + 100` = 22100.
     - Then the client sent RoomRegister (cmd 115) and 22004 `{connectionRoomId, sdpData}`, answered 23004 `{"status":0}`. It sent cmd 103 (42 bytes) and cmd 127 (1 byte), both unanswered, and then called `battle/start`.
     - Right after `battle/start` it closed its matching-listener session. That is the session that sent this match's 12017; the sid was compared.
     - No redirect was sent.
  2. `CsmsCodec.ParseCore` requires an 18-digit ASCII user id at offset 14, zero bytes at 32..46, and the value 24 at offset 46. The live header carries the 32-character login token at 14..46 (`GameMessage`: "user id, 32 bytes"), and offset 46 is the request serial: 24 on the session listener in the log above, and 25 and up in the harness. So `ProcessCsmsAsync` throws on every live 22000, returns `false`, and the players branch `return`s: the real client gets no reply and no redirect.
  3. Milestone B proved the same for 12xxx: the live frame is `GameMessage` (serial echo at byte 46, app version in the header, no 4-byte push prefix).
- What changes: the session listener parses 22xxx with `GameMessage.Parse`. It builds a `CsmsPacket` from it (as B did, so `ConnectionRoomCoordinator.Handle(CsmsPacket)` keeps its signature). It frames every reply and push with the target's own latest 22xxx request (`target.LastConnectionRequest.Reply(id, json)`) on command 22000 with status 0x01, exactly as `HandlePracticeConnectionAsync` does. `ProcessCsmsAsync` is deleted.
- A non-CSMS 0x55F0 payload still gets the probe redirect (bots switch, unchanged). A 22xxx from a user the coordinator does not know falls back to `HandlePracticeConnectionAsync`, the live-accepted single-player answer.
- `ConnectionRoomCoordinator` owns the room state. It asks `MatchmakingCoordinator` (new `FindConnectionGroup`) which group and which humans belong to the sender's match. Requests other than attach (22002, 22004, 22005) find the room by membership. The reason: the live client closes its matching session after `battle/start`, the matching FIN removes the player from `MatchmakingCoordinator`, and `GetConnectionBinding` then throws.
- Lock order: `ConnectionRoomCoordinator._sync`, then `MatchmakingCoordinator._sync`, never the reverse.

**Tech Stack:** C# / .NET 10, xUnit (`ProtocolTests`, `BreakerApiFactory`, protocol harness). Tests run only through the Docker build.

**Spec:** Roadmap doc https://claude.ai/artifact/KZViPgR43jnmqAfHhtkEVB: the milestone C row, plus the old M2c section (requirements and acceptance checklist). Tracker `docs/matchmaking-plan.md`, tasks C0-C4. Source of the C0 finding: the milestone B final review (2026-11-30), Important #3:
- `HandleCasualPlayersAsync` keys `_players` by the header user id, which is the 32-hex login token (`AccountTokenService`, an HMAC).
- Every `ApiEndpoints` coordinator call uses `identity.ResolveUserId(body).ToString()`, the decimal long. See `ApiEndpoints.cs` ~94-96, 109-111, 469-471, 497-502 and 675-677.
- So `HasConnectionRoom`/`StartBattle`/`CompleteBattle` never match for live-frame players, `_activeBattles` stays empty, and groups are never freed after a match.

## Global Constraints

- Players mode and bots mode as shipped in milestone B keep passing: the whole suite, 159 tests, stays green. Bots mode and practice behaviour stay unchanged.
- The coordinator's public API stays source-compatible for its existing callers. The fix belongs at the boundary in `ApiEndpoints`, or in one mapping helper, not in each coordinator method.
- Never log the full login token at Information level in new code. Truncate it to 8 characters.
- Build/test command:
  `powershell -NoProfile -File <tooling repo>\build\Build-Breakers.ps1 -Repo "<worktree>" -WorkingTree -Component server -NoRuntimeImage`
  It passes when the output ends `Passed!  - Failed:     0`.
- Commits:
  - Use `git -c user.name=local -c user.email=local@localhost commit`.
  - Run `. <tooling repo>\config.ps1; Assert-RepoConfigSafe "<worktree>"` first, after `Set-ExecutionPolicy -Scope Process Bypass`.
  - Never add `db.sqlite3`. Never push.
  - Tick the tracker in the same commit.

**Part 2 (C1-C4) adds:**
- **Baseline after C0:** 160 passed. Each task adds tests; none may be skipped or deleted. A rewritten test keeps what it proved, as named in its task.
- **One wire format.** Players-mode 22xxx replies and pushes are `target.LastConnectionRequest.Reply(id, json)`, sent with `SendDatAsync(udp, target, CmdCasualConnection, target.LastConnectionVersion, 0x01, frame, ct)`. These are the calls `HandlePracticeConnectionAsync` uses. A target with no `LastConnectionRequest` is skipped and logged. Players-mode 22xxx never sends a redirect.
- **Live rules** (run 20261129-224706, above):
  - The host's 22000 carries `connectionRoomId` = the 12105 `battleRoomId`, not the 12119 `connectionRoomId`. In that run 12119 arrived only after `battle/start`, so the host does not need it. The id a non-host sends on 22001 is unproven. `StartCasualAutofill` notes that the non-host branch needs 12119, so the harness non-hosts send the 12119 `connectionRoomId`, and the server accepts either id.
  - 23000/23001 is `{status:0, diarkisRoomId:"<battleRoomId>-conn"}`. The client reuses that id as `p2p_room_id` in its SDP and registers it with cmd 115.
  - 22100 is `{roomMemberList:[{userId}]}`, with no `status` key.
  - RoomRegister (cmd 115, version 1) is answered with status 1 and an empty payload.
  - RoomLeave (cmd 102, version 1) is sent twice at match end and is answered with status 1 and an empty payload (`DiarkisUdpService` comment, live 2026-11-11). Unanswered, the client stayed on "now loading".
  - 22004 `sdpData` is JSON text with duplicate keys (`"pf_uid":7656…,"pf_uid":"7656…"`). Store and forward it as the exact string; never parse or re-serialize it.
- **Identity:** the coordinators key players by the 32-character token in the CSMS header (C0). The session listener sets `session.UserId` from each 22xxx `GameMessage.UserId`.
- **The session listener never touches matchmaking state.** It is built without a `MatchmakingCoordinator`, as in `Program.cs`. Its FIN and idle timeout only detach the user from the connection room.
- **Every 22000-22099 request gets a reply**, as B6a did for 12xxx. An unknown id gets `{status:0}` at id + 1000 and a log line; it never throws away the session.
- **Not in this plan:**
  - Mesh and relay room commands (11, 14, 101, 103, 19, 24, 104, 301). They stay as the Nov-08 synthetic code has them. The live cmd 103 is 42 bytes, not the 69 that `RegisterMemberId` expects, so it throws, is logged and goes unanswered, as in bots mode. No mesh is built. That is F2's question. The one change is cmd 127 from a member: today it is answered `[0]`, and C1 leaves it unanswered, as the live-accepted bots run did (ruling).
  - A timeout for a member who never attaches.
  - The real-client check (E1).

## Review Focus

1. **A player who never logged in over HTTP** (no auth session) but sends CSMS frames: the API path must not throw for them, and the coordinator behaves as before.
2. **Two accounts' ids:** the mapping is per account. Player A's battle start must never mark player B's group.
3. **Token rotation:** if the server key or the token changes between login and battle start, the conversion must not silently map to a stale player.
4. **Pushes carry their target's own header.** A 22100 or 22104 to B, triggered by A's request, uses B's latest 22xxx header (user id, serial). Test: C2 `PlayersMode_NClients_SdpReachesEveryOtherPlayer` checks each 22104's header `UserId`.
5. **Session-listener FIN or idle timeout never dissolves a match or ends a battle.** Test: C4 `PlayersMode_SessionListenerFin_DetachesOnlyThatPlayer` checks `Coordinator.HasConnectionRoom(b)` after b's session FIN.
6. **22002/22005 after matchmaking forgot the player** (the live client closes its matching session after `battle/start`). Test: C3 `PlayersMode_ReportAfterMatchingSessionClosed_IsAnswered`.
7. **A requeued player is in exactly one connection room**, and room commands go to the current one. Test: C4 `AttachToANewRoom_LeavesTheOldRoom`.
8. **SDP forwarded byte for byte**, duplicate keys included. Test: C2 `PlayersMode_SdpIsForwardedVerbatim`.

---

### Task C0: One user id between ApiEndpoints and MatchmakingCoordinator

**Status: done 2026-11-30**, commit 60b74b6 (`ApiIntegrationTests.BattleStartAndResult_UseTheQueueIdentity`; suite 160 passed).

**Files:**
- Modify: `BreakerServer/BreakerServer/Endpoints/ApiEndpoints.cs`: the coordinator calls at ~94-96, 109-111, 469-471, 497-502 and 675-677.
- Possibly modify: `BreakerServer/BreakerServer/Authentication/AccountTokenService.cs` or `AuthSessionRegistry.cs`, if a decimal-id-to-token helper is missing.
- Test: `BreakerServer/ProtocolTests/ApiIntegrationTests.cs`; a new cross-space test.
- Modify: `docs/matchmaking-plan.md`: tick C0, and set milestone C's status row to `in progress`.

**Interfaces:**
- Produces: one helper, for example `string CoordinatorUserId(long userId)`, that returns the same token the game sends in CSMS headers for that account. Every `ApiEndpoints` coordinator call uses it.

- [ ] **Step 1: Write the failing cross-space test** `BattleStartAndResult_UseTheQueueIdentity` in `ApiIntegrationTests`:
  1. Log an account in through the HTTP API, as the existing tests do, to get its decimal id and its token.
  2. Drive two players through the coordinator with `CsmsPacket`s whose `UserId` is each account's TOKEN, to form a match (`MatchSize = 2` through `ExtraSettings`).
  3. Call the battle-start endpoint for player A with its decimal-id body. Then `coordinator.HasActiveBattle(<A's token>) == true`.
  4. Call the battle-result endpoint. Then the group is freed: `HasConnectionRoom(<A's token>) == false`.
- [ ] **Step 2: Run it; verify it fails** (`HasActiveBattle` false).
- [ ] **Step 3: Implement the helper and use it at every coordinator call site in `ApiEndpoints`.**
- [ ] **Step 4: Run the suite; verify it passes** (160+ passed).
- [ ] **Step 5: Tracker and commit** `"C0: battle API and casual queue share one user id (login token)"`.

---

### Task C1: All N players attach to one connection room; 22100 lists everyone

Tracker C1. Today a live 22000 in players mode gets no answer (Architecture, evidence 2).

**Files:**
- Modify: `BreakerServer/BreakerServer/Network/DiarkisUdpService.cs`:
  - the players branch of `HandleSecureCommandAsync`;
  - new methods `HandleConnectionPlayersAsync` and `SendConnectionAsync`;
  - delete `ProcessCsmsAsync`;
  - `Session` gains `LastConnectionRequest` and `LastConnectionVersion`;
  - the class summary.
- Modify: `BreakerServer/BreakerServer/Services/ConnectionRoomCoordinator.cs`: `Handle`, `Attach`, `Room`, the 115 case, and the new members below.
- Modify: `BreakerServer/BreakerServer/Services/MatchmakingCoordinator.cs`: `ConnectionGroup`, `FindConnectionGroup`.
- Modify: `BreakerServer/ProtocolTests/Harness/GameClient.cs`, `BreakerServer/ProtocolTests/Harness/CasualMatchmakingHarnessTests.cs` (`HarnessServer`, new `ConnectionFlow`, tests).
- Modify (rewrite to the live frame; keep what each test proves):
  - `BreakerServer/ProtocolTests/DiarkisUdpServiceTests.cs`:
    - `ConnectionAttachEmitsCsmsSequenceOverUdp` becomes `ConnectionAttachEmitsLiveFrameSequenceOverUdp` (an attach is answered on the encrypted UDP path, in order);
    - `SessionProbeRedirectsAndKeySetCarriesToRealListener` (the probe redirect and the key carry-over);
    - `FragmentedConnectionRoomCsmsTriggersRedirect` becomes `FragmentedConnectionRequestIsReassembledAndAnswered`.
  - `BreakerServer/ProtocolTests/ConnectionRoomCoordinatorTests.cs` `EightMembersAttachExchangeMeshRelayAndDissolve`: the attach assertions.
- Modify: `docs/matchmaking-plan.md`. Modify: `docs/new-matchmaking-research.md`: append a dated entry with the live evidence from the Architecture section, ids and shapes only, no tokens.

**Interfaces:**
- Produces in `MatchmakingCoordinator.cs`: `public sealed record ConnectionGroup(string ConnectionRoomId, string BattleRoomId, IReadOnlyList<string> HumanUserIds);` and `public ConnectionGroup? FindConnectionGroup(string userId)`. It returns `null` when the user is in no group. `HumanUserIds` lists the group's humans in group order; bots are never in it, because bots are not in the 12105 role list and never attach.
- Produces on `ConnectionRoomCoordinator`:
  - `public int RoomCount { get; }`;
  - `public int MemberCount { get; }`, the members summed over all rooms;
  - `public bool Owns(string? userId)`, true when `FindConnectionGroup(userId)` is not null or the user is a room member.
- `Handle(CsmsPacket)` keeps its signature. For 22000 and 22001, from anyone, in any order:
  - Look up the sender's `ConnectionGroup`. The room is keyed by `ConnectionRoomId` and created on the first attach.
  - If the body's `connectionRoomId` is neither `BattleRoomId` nor `ConnectionRoomId`, log a warning and use the group anyway.
  - Reply 23000 or 23001 `{status:0, diarkisRoomId:"<BattleRoomId>-conn"}`. Every member gets the same id.
  - The first time every `HumanUserIds` entry has attached, push 22100 `{roomMemberList:[{userId}…]}` (in `HumanUserIds` order) to every member. A member that attaches again after that gets its reply plus its own 22100.
  - No 22101 or 22104 on attach.
- Ruling, 22000 versus 22001: the host and non-hosts are treated alike. Bots mode answers both the same way, and only 22000 (the host) is in a live log.
- Ruling, 22100 timing: 22100 waits for the last human, per the roadmap's M2c ("sent only when both have attached"). Live: the client sends 22004 only after 23000 and 22100 (`HandlePracticeConnectionAsync` comment).
- Ruling, 22100 size: the list is not paged. 8 × `{"userId":"<32 chars>"}` is about 350 bytes, under the 1200-byte chunk. The paging rule was for the 4,410-byte 12101.
- Room command 115 from a member returns `new OutgoingRoomCommand(userId, 115, 1, 1, [])`, the bots-mode answer (was version 0 with payload "OK").
- Room command 127 from a member returns `[]` (was `[0]` with status 0). Ruling: the bots run that the client accepted left 127 unanswered.
- Produces on `DiarkisUdpService.Session`: `public GameMessage? LastConnectionRequest;` and `public byte LastConnectionVersion = 1;`.
- Produces in `DiarkisUdpService`: `private async Task SendConnectionAsync(UdpClient udp, IReadOnlyList<OutgoingCsms> messages, CancellationToken ct)`. Never call it under `_gate`.
- Produces in `DiarkisUdpService`, `HandleConnectionPlayersAsync(UdpClient udp, Session session, byte version, byte[] plaintext, CancellationToken ct)`. It runs on the session listener in players mode, for cmd 22000 when `IsGameMessage(plaintext)`. It does the following:
  - parses with `GameMessage.Parse`, and drops unreadable frames with a log, as `HandleCasualPlayersAsync` does;
  - sets `session.UserId`, `session.Platform = 3`, `session.LastConnectionRequest` and `session.LastConnectionVersion`;
  - if `connectionRooms.Owns(msg.UserId)` is false, logs and calls `HandlePracticeConnectionAsync(..., CmdCasualConnection)`;
  - otherwise calls `connectionRooms.Handle(new CsmsPacket(msg.UserId, 3, (uint)msg.Id, "025348", msg.Data, false))` and passes the result to `SendConnectionAsync`. An exception from the coordinator is logged and answered `{status:0}` at id + 1000.
- Routing: a non-CSMS 0x55F0 payload falls through to the bots switch (probe redirect). The `IsRoomMember` room-command branch stays, after this one.
- Produces in the harness:
  - `HarnessServer.StartAsync` also starts a session listener: `new DiarkisUdpService(options, logger, sessionListener: true, registry, null, coordinator: null, connectionRooms)`, with `ConnectionRooms = new ConnectionRoomCoordinator(Coordinator)` in players mode and `null` in bots mode.
  - `HarnessServer.ConnectionRooms`.
  - `HarnessServer.ConnectSessionAsync(string name, int n)`, which connects to `UdpSessionPort` with a fresh `Registry.Create()`.
  - `GameClient`:
    - `public static byte[] BuildRequestFrame(string userId, int id, string json, uint serial)` (the current private builder, made static);
    - `public Task SendRoomCommandAsync(ushort command, byte version, byte[] plaintext)`;
    - `public Task<RoomReply> ExpectRoomCommandAsync(ushort command, string stage, TimeSpan? within = null)`, with `internal sealed record RoomReply(ushort Command, byte Version, byte? Status, byte[] Plaintext)`. Non-CSMS server commands go to a second inbox instead of being dropped.
  - `public static Task<HarnessMatch> ConnectionFlow.AllJoinedAsync(HarnessServer server, int n)`, in a new `internal static class ConnectionFlow` next to `CasualFlow`. It queues n clients (client1 wants 10, the rest 11, as in B7) and waits for 12105 and 12119 on each. It connects each to the session listener and sends, concurrently:
    - the role-10 user: 22000 `{connectionRoomId: <12105 battleRoomId>}`, the live host shape;
    - the others: 22001 `{connectionRoomId: <12119 connectionRoomId>}`, the ruling above.

    It expects the reply and one 22100 on each.
  - `internal sealed record HarnessMatch(IReadOnlyList<GameClient> Matching, IReadOnlyList<GameClient> Sessions, string BattleRoomId, string ConnectionRoomId, string HostUserId) : IDisposable`. `Matching[i]` and `Sessions[i]` share the user id `HarnessUserId(i + 1)`. `Dispose` disposes every client.

- [ ] **Step 1: Write the failing tests** in `CasualMatchmakingHarnessTests`:
  - `PlayersMode_NClients_AllJoinOneConnectionRoom` (`[Theory]` 2, 4, 8; `MatchSize = n`). Drive the flow by hand, as `AllJoinedAsync` will. Each session client:
    - gets 23000 (host) or 23001 with `status == 0`, `Serial == LastSerial` and `diarkisRoomId == battleRoomId + "-conn"`, the same for all;
    - gets exactly one 22100 whose `roomMemberList` user ids, sorted, equal all n user ids, at a `Received` index after that reply;
    - got no 0x0002 redirect (`ExpectRoomCommandAsync(0x0002, …, 1 s)` throws).

    Then `server.ConnectionRooms.RoomCount == 1` and `MemberCount == n`.
  - `PlayersMode_AllJoinedWaitsForTheLastMember` (n = 2): a attaches; `a.ExpectAsync(22100, "early", 1 s)` throws. Then b attaches, and a and b each get 22100 listing both.
  - `PlayersMode_RoomRegisterFromMember_GetsTheBotsModeAnswer`: after `AllJoinedAsync(server, 2)`, the host sends cmd 115 version 1 (any body) and gets cmd 115 with `Status == 1` and an empty `Plaintext`. It then sends cmd 127 version 1 `[0]`, and `ExpectRoomCommandAsync(127, …, 1 s)` throws.
  - `PlayersMode_ConnectionRequestWithoutMatch_GetsTheSinglePlayerAnswer`: a session client that never queued sends 22000 `{connectionRoomId:"x"}`. It gets 23000 `diarkisRoomId == "x-conn"` and a 22100 listing only itself. `RoomCount == 0`.
- [ ] **Step 2: Run the build/test command; verify it fails** (no 23000 within 5 s).
- [ ] **Step 3: Implement** the coordinator, `FindConnectionGroup`, the routing, `HandleConnectionPlayersAsync` and `SendConnectionAsync`. `SendConnectionAsync` is the 22000 twin of `TrySendCasualAsync`: it frames each message per target session, skips targets with no header, and logs and skips one failed send. Then build the harness additions.
- [ ] **Step 4: Rewrite the four existing tests.**
  - `ConnectionAttachEmitsLiveFrameSequenceOverUdp`: `MatchSize = 1`, one user `GameClient.HarnessUserId(1)`. Build 12000/12017 through the coordinator. The session listener is built with `connectionRooms` only. A `BuildRequestFrame` 22001 gets 23001, then 22100, both cmd 0x55F0 and status 1, parsed with `GameMessage.Parse`. No 0x0002 follows.
  - `SessionProbeRedirectsAndKeySetCarriesToRealListener`: the probe body becomes 16 zero bytes (not CSMS). The rest is unchanged.
  - `FragmentedConnectionRequestIsReassembledAndAnswered`: a fragmented `BuildRequestFrame` 22001 from a user with no match gets 23001.
  - `EightMembersAttachExchangeMeshRelayAndDissolve`: attaches 1-7 return only 23001; attach 8 returns 23001 plus eight 22100, each listing 8 users. Each 23001 `diarkisRoomId` equals `FindConnectionGroup(UserId(1))!.BattleRoomId + "-conn"`. The mesh part keeps the 52-character `Room.DiarkisRoomId` (mesh is out of scope). The test now reads that id from the cmd 101 reply (`Encoding.ASCII.GetString(create[0].Plaintext, 4, 52)`) instead of from 23001, and the rest of the test is unchanged.
- [ ] **Step 5: Run the build/test command; verify it passes.**
- [ ] **Step 6: Tracker and research log:** tick C1 ` - done YYYY-MM-DD, PlayersMode_NClients_AllJoinOneConnectionRoom`, using the commit date. Append the research-log entry.
- [ ] **Step 7: Commit** `"C1: players-mode 22xxx on the live GameMessage frame; all N humans attach to one room, 22100 when the last joins"`.

---

### Task C2: 22004 SDP from each player reaches every other player

Tracker C2.

**Files:**
- Modify: `BreakerServer/BreakerServer/Services/ConnectionRoomCoordinator.cs` (the 22004 case)
- Modify: `BreakerServer/ProtocolTests/Harness/GameClient.cs` (`SteamId`), `CasualMatchmakingHarnessTests.cs` (`CasualFlow.Sdp`, tests)
- Modify: `docs/matchmaking-plan.md`

**Interfaces:**
- 22004 `{connectionRoomId, sdpData}`. The room is found by membership. The member's `SdpData` is set to the exact string. Output:
  1. 23004 `{status:0}` to the sender. This is the live reply.
  2. 22104 `{userId: sender, sdpData: <exact string>}` to every other member, in room order.
- 22004 from a user in no room gets 23004 `{status:0}` and a warning.
- Consumes (C1):
  - `ConnectionFlow.AllJoinedAsync(HarnessServer, int) → Task<HarnessMatch>` and `HarnessMatch(Matching, Sessions, BattleRoomId, ConnectionRoomId, HostUserId)`;
  - `ConnectionRoomCoordinator.Handle(CsmsPacket)`, `Owns(string?)`, `RoomCount` and `MemberCount`;
  - `GameReply.UserId` (the header user id);
  - `SendConnectionAsync`, which frames each push with its target's `LastConnectionRequest`.
- Ruling: the push id and shape come from the Nov-08 synthetic coordinator. `docs/matchmaking-networking.html` lists 22104 under the attach pushes from the restoration's captures. No live log or decomp class proves it. A 12102 re-push on the matching session is the alternative if E1 shows the client ignores 22104.
- Ruling: the server never edits `pf_uid` or `p2p_uid`. The client already puts its real SteamID and token in its SDP (live log), so "real `pf_uid` / `p2p_uid`" means "forwarded unchanged".
- Produces: `GameClient.SteamId` (`long`) = `76561199900000000 + n`. `CasualFlow.Sdp` writes `pf_uid = client.SteamId.ToString()`, replacing the shared `"76561199900000001"`.
- Produces: `public static Task ConnectionFlow.ExchangeSdpAsync(HarnessMatch match)`. Every session sends 22004 `{connectionRoomId: BattleRoomId, sdpData: CasualFlow.Sdp(matching client, true)}` and expects 23004.

- [ ] **Step 1: Write the failing tests:**
  - `PlayersMode_NClients_SdpReachesEveryOtherPlayer` (`[Theory]` 2, 4, 8). After `AllJoinedAsync` and `ExchangeSdpAsync`, each session client:
    - receives exactly n − 1 22104 pushes (wait up to 5 s each);
    - their `userId` values equal the other n − 1 user ids, and none is its own;
    - each `sdpData` parses with `pf_uid == other.SteamId.ToString()` and `p2p_uid == other.UserId`;
    - each 22104 header `UserId` is the receiver's own user id (Review Focus 4).
  - `PlayersMode_SdpIsForwardedVerbatim` (n = 2): a sends 22004 with `sdpData` = `"{\"p2p_uid\":\"" + a.UserId + "\",\"pf_uid\":" + a.SteamId + ",\"pf_uid\":\"" + a.SteamId + "\"}"`, the live duplicate-key shape. b's 22104 `sdpData` is equal to it as a string (`Assert.Equal`, ordinal).
- [ ] **Step 2: Run the build/test command; verify it fails.** Expected: no 22104 (today 22104 goes only to the sender).
- [ ] **Step 3: Implement the 22004 case.**
- [ ] **Step 4: Run the build/test command; verify it passes.**
- [ ] **Step 5: Tracker:** tick C2 ` - done YYYY-MM-DD, PlayersMode_NClients_SdpReachesEveryOtherPlayer`.
- [ ] **Step 6: Commit** `"C2: 22004 SDP forwarded verbatim to every other member as 22104"`.

---

### Task C3: 22002 is the end-of-match report; 22005 lists every player

Tracker C3.

**Files:**
- Modify: `BreakerServer/BreakerServer/Services/ConnectionRoomCoordinator.cs`: the 22002 and 22005 cases, the unknown-id default, `Member.BattleFinished`, and the `Leave` method (deleted).
- Modify: `BreakerServer/ProtocolTests/Harness/CasualMatchmakingHarnessTests.cs`; `BreakerServer/ProtocolTests/ConnectionRoomCoordinatorTests.cs` (the final 22002 loop of `EightMembersAttachExchangeMeshRelayAndDissolve`).
- Modify: `docs/matchmaking-plan.md`.

**Interfaces:**
- Consumes (C1, C2):
  - `ConnectionFlow.AllJoinedAsync(HarnessServer, int) → Task<HarnessMatch>` and `ConnectionFlow.ExchangeSdpAsync(HarnessMatch) → Task`;
  - `HarnessServer.Coordinator` / `ConnectionRooms`, plus `ConnectionRooms.MemberCount`;
  - `MatchmakingCoordinator.StartBattle(string userId, string leader)` and `HasConnectionRoom(string)`;
  - `GameClient.FinAsync()`.
- 22002 `ProtocolRequestCasualReportBattleFinish`. Decomp `sub_14077F710`: `roomId`, plus a list of `{userId, holePunchingState, rttAtConnectionCheck, rttAtBattleEnd}` named `usertList` in the SDK header.
  - The room is found by membership. The server sets `member.BattleFinished = true` and replies 23002 `{status:0}`.
  - The member stays in the room. No 22105 is sent.
  - The list is logged only, never parsed, because its JSON key is unproven.
- 22005 CheckBattleFinish. The body is ignored; the room is found by membership. Reply 23005 `{status:0, userList:[{userId, isBattleFinished}]}`, one entry per member who attached to this room, in attach order. `isBattleFinished` is true when the member sent 22002 or detached (C4).
- Ruling, 22005 shape: from the bots and practice path (`HandlePracticeConnectionAsync` case 5), which the client accepted live. The values are the server's reading.
- Ruling, report order: the order of 22002 against `battle/result` is unknown. Neither depends on the other.
- Any other id in 22000-22099 (for example 22003 `ReportAFK`) gets `{status:0}` at id + 1000 and a log line `Connection room: unhandled request <id>`. Today it throws.
- A 22002 or 22005 from a user in no room gets `{status:0}` at id + 1000 plus a warning. For 22005 this is `userList: []`.

- [ ] **Step 1: Write the failing tests** (harness):
  - `PlayersMode_BattleFinish_ReportThenCheckListsEveryPlayer` (`[Theory]` 2, 4, 8). After `AllJoinedAsync` and `ExchangeSdpAsync`:
    1. The host sends 22002 `{roomId: BattleRoomId + "-conn", usertList: []}` and gets 23002 with `status == 0`.
    2. Every session sends 22005 `{}`. Each `userList` has n entries; the user ids, sorted, equal all n; `isBattleFinished` is true for the host only.
    3. Every other session sends 22002. Every session sends 22005 again, and all n entries are true.
    4. `ConnectionRooms.MemberCount == n`, and no client received a 22105.
  - `PlayersMode_ReportAfterMatchingSessionClosed_IsAnswered` (n = 2). `server.Coordinator.StartBattle(a, a)`, then `a`'s matching client `FinAsync()`. Poll until `Coordinator.HasConnectionRoom(a) == false`. a's session sends 22002 and gets 23002 `status == 0`; 22005 lists both users.
  - `PlayersMode_UnknownConnectionRequest_IsAnswered` (`[Theory]` 22003, 22099): after `AllJoinedAsync(server, 2)`, the host sends the id with `{}` and gets id + 1000 with `status == 0`. Then a 22005 is still answered.
- [ ] **Step 2: Run the build/test command; verify it fails** (22002 removes the member today, so the second 22005 lists n − 1 or throws).
- [ ] **Step 3: Implement.** In `EightMembersAttachExchangeMeshRelayAndDissolve`, the final loop sends 22002 for each user. It asserts the 23002 reply and `MemberCount == 8`, and drops the 22105 and missing-room assertions; C4 brings dissolution back through cmd 102.
- [ ] **Step 4: Run the build/test command; verify it passes.**
- [ ] **Step 5: Tracker:** tick C3 ` - done YYYY-MM-DD, PlayersMode_BattleFinish_ReportThenCheckListsEveryPlayer`.
- [ ] **Step 6: Commit** `"C3: 22002 is the battle-finish report (member stays); 22005 lists every member; unknown 22xxx answered"`.

---

### Task C4: Teardown and requeue with no leftover state

Tracker C4. This is the milestone-C acceptance test.

**Files:**
- Modify: `BreakerServer/BreakerServer/Services/ConnectionRoomCoordinator.cs`: the 102 case, `RemoveMember`, and attach leaving the old room.
- Modify: `BreakerServer/BreakerServer/Network/DiarkisUdpService.cs`: the FIN and idle-timeout paths call `RemoveMember` when the user's last session on this listener goes.
- Modify: `BreakerServer/ProtocolTests/Harness/CasualMatchmakingHarnessTests.cs`; `BreakerServer/ProtocolTests/ConnectionRoomCoordinatorTests.cs`.
- Modify: `docs/matchmaking-plan.md`: tick C4; milestone C row → `done (server, synthetic clients; real-client check in E1)`.

**Interfaces:**
- Consumes (C1-C3):
  - `ConnectionFlow.AllJoinedAsync` / `ExchangeSdpAsync`, `HarnessMatch`;
  - `GameClient.SendRoomCommandAsync(ushort, byte, byte[])` and `ExpectRoomCommandAsync(ushort, string, TimeSpan?) → Task<RoomReply>`;
  - `ConnectionRooms.RoomCount` / `MemberCount`;
  - `MatchmakingCoordinator.StartBattle`, `HasActiveBattle`, `CompleteBattle`, `HasConnectionRoom`, `PlayerCount` and `QueueCount`;
  - `CasualFlow.QueueAsync(GameClient, int)`.
- Produces: `public void RemoveMember(string userId)` on `ConnectionRoomCoordinator`. It removes the user from its room and marks it finished for any later 22005 of the others. It removes the room when it is empty.
- The service calls `RemoveMember` under the same rule as `RemoveUserIfLastSession`: no other session of that user on this listener. It calls it after the session leaves `_sessions`, on FIN and on the 30-minute idle removal in `RetransmitTickAsync`. It is only called when `connectionRooms` is not null.
- Room command 102 version 1 from a member:
  - returns `[new OutgoingRoomCommand(userId, 102, 1, 1, [])]` and calls `RemoveMember`;
  - the payload is not parsed (the live layout is "room id + user id, then user id", not the 70 bytes `Detach` checks);
  - nothing is sent to the others;
  - the second live 102 comes from a non-member and gets the bots-mode answer.
- Ruling, 102: it is the leave signal, with the bots-mode answer the client accepted live (2026-11-11). Detach notices to the others (cmd 102/14 or 22105) are dropped. No live evidence shows them, and the others are leaving too.
- An attach (22000/22001) from a user who is a member of another room first removes them from it, as `RemoveMember` does.
- Matchmaking side, no change: the live client closes its matching session after `battle/start`. `RemoveSession` then removes the player without a 12116 because the battle started (C0). `battle/result` calls `CompleteBattle` only `if (HasActiveBattle)`.
- Produces: `public static Task<int> ConnectionFlow.FinishAsync(HarnessServer server, HarnessMatch match, bool closeMatching)`. It plays the end of a match and returns how many `CompleteBattle` calls step 3 made:
  1. For each user, `Coordinator.StartBattle(user, match.HostUserId)` (the `battle/start` stand-in; C0 tested the HTTP mapping). With `closeMatching`, that user's matching client then sends `FinAsync()` (live, run 20261129-224706). Without it, the matching session stays open, as the `IdleTimeout` comment saw during a 7-minute match. With `closeMatching`, it polls up to 2 s for `Coordinator.PlayerCount == 0` before step 2, so step 3 sees the FINs.
  2. Each session sends 22002 and expects 23002; then 22005 and expects all n true.
  3. For each user, `if (Coordinator.HasActiveBattle(u)) Coordinator.CompleteBattle(u)`, which is the `battle/result` stand-in, mirroring `ApiEndpoints`. After a matching FIN this is a no-op, because `RemoveSession` already cleared the battle.
  4. Each session sends cmd 102 version 1 twice, with `Encoding.ASCII.GetBytes(BattleRoomId + "-conn" + userId)` and then `Encoding.ASCII.GetBytes(userId)`. Each gets cmd 102 status 1 both times.
  5. Each session `FinAsync()`.

- [ ] **Step 1: Write the failing tests:**
  - `PlayersMode_NClients_FinishTeardownAndRequeue_LeaveNoState` (`[Theory]` 2, 4, 8):
    1. `m1 = AllJoinedAsync`, `ExchangeSdpAsync(m1)`; `FinishAsync(server, m1, closeMatching: true)` returns 0.
    2. Poll up to 2 s, then assert `ConnectionRooms.RoomCount == 0`, `ConnectionRooms.MemberCount == 0`, `Coordinator.PlayerCount == 0`, `Coordinator.QueueCount == 0`, and `HasActiveBattle(u) == false` for every user.
    3. Requeue on fresh connections: `m2 = AllJoinedAsync(server, n)` with the same user ids. `m2.BattleRoomId != m1.BattleRoomId`, `RoomCount == 1`, `MemberCount == n`, and no client of `m1` or `m2` received a 12116.
  - `PlayersMode_MatchingSessionsStayOpen_CompleteBattleCleansUpAndRequeues` (n = 2). `FinishAsync(server, m, closeMatching: false)` returns 2. Then `Coordinator.PlayerCount == 0` and, after polling, `RoomCount == 0`.
    - Then both `m.Matching` clients run `CasualFlow.QueueAsync` again on the same sessions and get a new 12105. No client received a 12116, and the new `battleRoomId != m.BattleRoomId`.
  - `PlayersMode_SessionListenerFin_DetachesOnlyThatPlayer` (n = 2). After `AllJoinedAsync`, b's session `FinAsync()`. Poll until `MemberCount == 1`. Then `RoomCount == 1` and `Coordinator.HasConnectionRoom(b.UserId) == true` (Review Focus 5). a's 22005 lists both users, with b `isBattleFinished == true`.
  - `AttachToANewRoom_LeavesTheOldRoom` (`ConnectionRoomCoordinatorTests`, `MatchSize = 1`). User u attaches to its room. Then u's matchmaking player is replaced through 12000/12017 (a new group). u attaches again. `RoomCount == 1` and `MemberCount == 1`, and room command 115 from u is answered.
  - `EightMembersAttachExchangeMeshRelayAndDissolve`: after the C3 report loop, send cmd 102 for each user; each returns one cmd 102 status 1 with an empty payload. Then `RoomCount == 0`, and `HandleRoomCommand(first, Envelope(11, []))` throws `InvalidDataException` (missing room, as before).
- [ ] **Step 2: Run the build/test command; verify it fails.** Expected: `RoomCount == 1` after teardown, or cmd 102 throws.
- [ ] **Step 3: Implement** `RemoveMember`, the 102 case, the leave-old-room-on-attach rule and the service hooks.
- [ ] **Step 4: Run the build/test command; verify it passes.** If a `[Theory]` case fails, read the failing `[clientN] stage '…'`, fix the cause, and add a narrower regression test next to the fix.
- [ ] **Step 5: Tracker:** tick C4 ` - done YYYY-MM-DD, PlayersMode_NClients_FinishTeardownAndRequeue_LeaveNoState`; milestone C status → `done (server, synthetic clients; real-client check in E1)`.
- [ ] **Step 6: Commit** `"C4: connection-room teardown (RoomLeave, session FIN/idle) and requeue leave no state; 2/4/8-client acceptance"`.
