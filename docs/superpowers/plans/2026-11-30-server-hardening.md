# Server hardening (B8, C5) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**C5 was built differently (2026-12-07):** the game ignores a 12116 about another room, so the others get 12123 and stay queued. See the research log, "2026-12-07 - C5/E8".

**Goal:** Two server fixes found by milestone C's final review: a requeue clears a stale battle entry (B8), and a connection room whose humans don't all attach within a deadline dissolves the match instead of leaving the attached players waiting for 22100 forever (C5).

**Architecture:** B8 is a two-line change in `MatchmakingCoordinator.DropForRejoin`, mirroring `RemoveSession`. C5 gives each connection room a creation time. The **matching** listener's tick asks `ConnectionRoomCoordinator` for rooms past the deadline (the connection-room lock), then asks `MatchmakingCoordinator` to dissolve those matches (the matchmaking lock). These calls run one after the other, never nested, which keeps the lock order: listener `_gate` → `ConnectionRoomCoordinator._sync` → `MatchmakingCoordinator._sync`. The 12116 notices go out on the matching listener, the same way the leave/FIN path sends them today.

**Tech Stack:** C#/.NET 10, xUnit, the in-process harness (`ProtocolTests/Harness`).

**Spec:** `docs/matchmaking-plan.md` tasks B8 and C5 (both added 2026-11-30 from milestone C's final review, `.superpowers/sdd/2026-11-30-connection-room/final-review.md` in the main checkout).

## Global Constraints

- **Tests:** run only through Docker: `powershell -NoProfile -File <tooling repo>\build\Build-Breakers.ps1 -Repo "<worktree>" -WorkingTree -Component server -NoRuntimeImage`. Baseline is 183 passed; bots mode and practice tests must pass unmodified.
- **Lock order:** listener `_gate` → `ConnectionRoomCoordinator._sync` → `MatchmakingCoordinator._sync`. `MatchmakingCoordinator` never calls `ConnectionRoomCoordinator`.
- **Users are keyed by the 32-character login token** (since C0) in both coordinators.
- **12116 shape is fixed** (existing `Dissolve`): `{status:0, battleRoomId, cancelPrivateRoomId, cancelPrivateRoomMemberList:[userId...]}`, pushed on the matching listener.
- **Members whose battle started** (`_activeBattles` holds them) never get 12116; milestone C owns them.
- **Commits:** before committing run `Set-ExecutionPolicy -Scope Process Bypass; . <tooling repo>\config.ps1; Assert-RepoConfigSafe "<worktree>"`. Commit with `git -c user.name=local -c user.email=local@localhost commit`, ending with the session's `Co-Authored-By` / `Claude-Session` lines. Never add `db.sqlite3`. Never push.
- **Tracker:** tick the task in `docs/matchmaking-plan.md` in the same commit, with the test name and suite count as evidence.

## Review Focus

1. **Late battle/result after a requeue:** with B8, the old battle's `battle/result` arriving after the player requeued must not remove the player's new queue entry or throw (`ApiEndpoints` checks `HasActiveBattle` first). (B8 test 2)
2. **All humans attached at the deadline:** a room that reached 22100 never expires, however old it is. (C5 test 2)
3. **A member's battle already started:** the deadline dissolve sends no 12116 to that member and does not remove its battle entry. (C5 test 3)
4. **Room already gone:** matchmaking forgot the group (a leave already dissolved it) when the deadline fires: no exception, no 12116, the room is still removed. (C5 test 4)
5. **Requeue after the deadline:** players who got the deadline 12116 can queue and match again with no leftover room or group. (C5 harness test)

---

### Task B8: A requeue clears a stale battle entry

**Files:**
- Modify: `BreakerServer/BreakerServer/Services/MatchmakingCoordinator.cs:309-316` (`DropForRejoin`)
- Test: `BreakerServer/ProtocolTests/MatchmakingCoordinatorTests.cs`

**Interfaces:**
- Consumes: `StartBattle(userId, leader)`, `HasActiveBattle(userId)`, `CompleteBattle(userId)`, 12000 create/12001 join via `Handle(CsmsPacket)`.
- Produces: nothing new; `DropForRejoin` behaves like `RemoveSession` for the battle entry.

- [ ] **Step 1: Write the failing tests**
  - `RequeueAfterUnfinishedBattle_ClearsTheBattleEntry`: form a 2-human match, `StartBattle` for both, then player A sends 12000 again (requeue without battle/result). Assert `HasActiveBattle(A)` is false. Then A and a third player C match; C leaves (12002) before battle/start. Assert A gets 12116 (today: none, because A's stale entry makes `Dissolve` skip A).
  - `LateBattleResultAfterRequeue_KeepsTheNewQueueEntry`: same start; after A's requeue, `HasActiveBattle(A)` is false, so the API's `battle/result` path skips `CompleteBattle`; assert `IsQueued(A)` (or `IsWaiting(A)`) stays true.
- [ ] **Step 2:** Run the suite. Expected: the first test FAILS (no 12116 to A / `HasActiveBattle(A)` true).
- [ ] **Step 3:** In `DropForRejoin`, take `var inBattle = _activeBattles.Remove(userId);` and dissolve the old group only when `!inBattle`. This is the same shape as `RemoveSession`. Update the method comment.
- [ ] **Step 4:** Run the suite. Expected: all pass (185).
- [ ] **Step 5:** Tick B8 in `docs/matchmaking-plan.md` and commit.

### Task C5: Per-room attach deadline

**Files:**
- Modify: `BreakerServer/BreakerServer/Configuration/BreakerOptions.cs`: add `public double ConnectionAttachDeadlineSeconds { get; set; } = 60;`
- Modify: `BreakerServer/BreakerServer/Services/ConnectionRoomCoordinator.cs`: `Room.CreatedAt`, `ExpireUnjoined`
- Modify: `BreakerServer/BreakerServer/Services/MatchmakingCoordinator.cs`: `DissolveUnjoined`
- Modify: `BreakerServer/BreakerServer/Network/DiarkisUdpService.cs` (`RetransmitTickAsync`, ~l.1318-1365)
- Modify: `BreakerServer/BreakerServer/Program.cs:41-46`: the matching listener also gets `connectionRooms:`
- Modify: `BreakerServer/ProtocolTests/Harness/CasualMatchmakingHarnessTests.cs:926-945` (`HarnessServer.StartAsync`): same wiring
- Test: `BreakerServer/ProtocolTests/ConnectionRoomCoordinatorTests.cs`, `MatchmakingCoordinatorTests.cs`, `Harness/CasualMatchmakingHarnessTests.cs`

**Interfaces:**
- Consumes: `MatchmakingCoordinator.FindConnectionGroup(userId)` → `ConnectionGroup(ConnectionRoomId, BattleRoomId, HumanUserIds)`; the private `Dissolve` and `Push`; `SendCasualAsync` on the matching listener.
- Produces:
  - `public sealed record UnjoinedRoom(string ConnectionRoomId, IReadOnlyList<string> Attached, IReadOnlyList<string> Missing);` in `ConnectionRoomCoordinator.cs`.
  - `ConnectionRoomCoordinator.ExpireUnjoined(DateTimeOffset now, TimeSpan deadline) -> IReadOnlyList<UnjoinedRoom>`: every room with `!AllJoined` and `now - CreatedAt >= deadline` is removed (members dropped, as `Leave` of the last member does) and returned. `Missing` = `Humans` never in `Attached`, plus attached members who left before all-joined. A room with `AllJoined` is never returned. Logs one Warning line per room: `Connection room {ConnectionRoomId}: attach deadline, {Attached}/{Humans} attached, dissolving`.
  - `Room.CreatedAt` = `DateTimeOffset.UtcNow` when `Attach` creates the room (first attach).
  - `MatchmakingCoordinator.DissolveUnjoined(string connectionRoomId, IReadOnlyList<string> missing) -> IReadOnlyList<OutgoingCsms>`: finds the group whose `ConnectionRoomId` matches. No group → `[]`. Otherwise every group member **without** an active battle gets 12116 (Global Constraints shape) with `cancelPrivateRoomMemberList` = `missing`. **This includes the missing humans themselves**, so a client stuck on "match found" is released too. `cancelPrivateRoomId` is the first missing human's `RoomId`. Each member goes back to "in room, not queued" (`Group = null`, `Completed = false`), and the group is gone.
  - Matching listener tick: after `coordinator.Expire(now)` and before `coordinator.Tick(now)`, do the following (under `_gate`, sequential calls):
    ```
    foreach (var room in connectionRooms?.ExpireUnjoined(now, deadline) ?? [])
        notices.AddRange(coordinator.DissolveUnjoined(room.ConnectionRoomId, room.Missing));
    ```
    `deadline` = `TimeSpan.FromSeconds(options.Value.ConnectionAttachDeadlineSeconds)`. The session listener does not run this (it has no matchmaking coordinator).

- [ ] **Step 1: Write the failing unit tests**
  - `ConnectionRoomCoordinatorTests.UnjoinedRoom_ExpiresAfterTheDeadline`: 2-human match, A attaches, B doesn't. `ExpireUnjoined(UtcNow + 59 s, 60 s)` → empty, `RoomCount` 1. `ExpireUnjoined(UtcNow + 61 s, 60 s)` → one room with `Attached == [A]`, `Missing == [B]`, and `RoomCount` 0.
  - `ConnectionRoomCoordinatorTests.AllJoinedRoom_NeverExpires`: both attach (22100 sent); `ExpireUnjoined(UtcNow + 1 h, 60 s)` → empty, `RoomCount` 1.
  - `MatchmakingCoordinatorTests.DissolveUnjoined_SkipsMembersWhoseBattleStarted`: 3-human group, `StartBattle(A)`; `DissolveUnjoined(roomId, [C])` → 12116 to B and C only, `cancelPrivateRoomMemberList == [C]`, and `HasActiveBattle(A)` stays true.
  - `MatchmakingCoordinatorTests.DissolveUnjoined_UnknownRoom_ReturnsNothing`: a dissolved or unknown room id → empty list, no throw.
- [ ] **Step 2:** Run the suite. Expected: compile errors / FAIL for the four new tests.
- [ ] **Step 3:** Implement the option, `Room.CreatedAt`, `ExpireUnjoined`, `UnjoinedRoom` and `DissolveUnjoined` per Interfaces.
- [ ] **Step 4:** Run the suite. Expected: the four tests pass, along with every earlier test.
- [ ] **Step 5: Write the failing harness test** `PlayersMode_MissingHuman_AttachDeadlineDissolvesAndRequeues` (n = 2):
  - Start the server with `configure: o => o.ConnectionAttachDeadlineSeconds = 2`, plus whatever players-mode options the existing players-mode tests use.
  - Two clients queue and get 12119.
  - Only client 1 attaches (22000 on the session listener). Within 2 s it gets 23000 and no 22100.
  - Within 2 + 3 s, **both** clients get 12116 on their matching session, with `cancelPrivateRoomMemberList == [client 2's userId]`.
  - `RoomCount` is 0.
  - Both queue again (12017), get 12119, both attach, and both get 22100: no leftover state.
- [ ] **Step 6:** Run the suite. Expected: the new harness test FAILS (no 12116) until the wiring is done.
- [ ] **Step 7:** Wire the tick, `Program.cs` and `HarnessServer.StartAsync` per Interfaces.
- [ ] **Step 8:** Run the suite. Expected: all pass (B8 count + 5).
- [ ] **Step 9:** Tick C5 in `docs/matchmaking-plan.md`. Note in the tick that the dissolve choice is provisional until E1. Also add one research-log line under the C1 entry in `docs/new-matchmaking-research.md`: "C5 dissolves via 12116 (not 22100 with the present members)", with the reason from the ruling below. Commit.

**Ruling recorded with this plan (controller, 2026-11-30):** on expiry, dissolve via 12116 rather than send 22100 with only the present members. Why: 12116 is the client's documented "match cancelled, back to room" path (decomp `sub_14055A370`), and the server already sends it when a human leaves before the battle. The alternative fails on live evidence: the 12105 role list still names the missing peer, and the client waits for every listed peer's connection data (live 2026-11-11, `DiarkisUdpService.cs` `TrialRoleList` comment). Cost if wrong: E1 shows the client ignoring a 12116 after 22000. Then `DissolveUnjoined`'s caller switches to a 22100-based release; the deadline and the tests for expiry stay.
