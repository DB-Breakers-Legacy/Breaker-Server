# New matchmaking research and restoration plan

Last updated: 2026-11-08

## Purpose

Track the remaining reverse engineering, server implementation, and verification
needed to make Dragon Ball: The Breakers matchmaking work end to end. This is the
active findings log; older reviews remain background evidence rather than proof
of the current implementation state.

The immediate goal is an eight-player match on private infrastructure: queue,
room assembly, role assignment, connection-room handoff, P2P setup, match
reporting, and requeue. Transport compatibility and CSMS framing must be restored
before queue logic.

## Implementation baseline

All code work must be based on `main` containing
[PR #5, cleanup for match making](https://github.com/DB-Breakers-Legacy/Breaker-Server/pull/5):

- Source branch: `cleanup/matchmaking-prep`
- Reviewed PR head: `22f49e8e35d2774457266d23fa8b7d542aaafb21`
- Merged: 2026-11-09 01:26:08 UTC
- Squash-merge commit on `main`: `f6ee3068bb1930325cfad5655b5ece8425bc46aa`
- Implementation branch: `matchmaking/restoration-main`

The reviewed PR head and squash-merge commit have identical tree SHA
`d2d3e1b203de44d4c57776d06c3b18b6617c0793`, so the baseline verification applies
to the merged code without drift. Recheck and record `origin/main` before later
code milestones. Do not recreate the deleted `DiarkisSessionUdpService`; PR #5
combines both listener roles in `DiarkisUdpService` and registers matching and
session listeners separately in `Program.cs`.

PR #5 establishes only the cleanup baseline:

- one UDP service with matching and session listener roles;
- per-client session-key resolution on the session listener;
- magic-based cleartext directory replies and focused directory/session tests;
- test logging configuration that works without event-log privileges.

It does not restore captured packet types, crypto, reliability, matching-handout
keys, CSMS, fragmentation in the live command path, or matchmaking state.

Related documents:

- [Header research](header-research.md)
- [Earlier matchmaking reconstruction](matchmaking-reconstruction.md)
- [Earlier restoration milestones](matchmaking-restoration-plan.md)
- [Managed rewrite review](csharp-rewrite-review.md)
- [Native networking review](new-review-netcode.md)
- [Captured Diarkis structure](../../docs/DBTB-API-Documentation/md/Structure/Diarkis.md)
- [Captured matchmaking flow](../../docs/DBTB-API-Documentation/md/API/Calls/Matchmaking_Flow.md)

## Evidence and safety rules

- Use decrypted captures first, executable RTTI/code second, public Diarkis
  documentation third, and exploratory notes last.
- Record the executable hash and build for every native address. Addresses here
  are preferred-image virtual addresses with image base `0x140000000`.
- The generated headers under `../../headers-dbreakers/generated` are RTTI
  metadata, not C++ declarations or recovered object layouts.
- A vtable address is not a function or hook target. Resolve and review each
  entry before assigning it a behavioral name.
- Label findings as confirmed, candidate/inferred, or unknown. Do not silently
  combine schemas or addresses from different builds.
- Start Ghidra work read-only. Define missing functions or data narrowly when
  required, and review decompilation before renaming or changing prototypes.
- Keep executables, Ghidra projects, packet captures, TLS keys, credentials, and
  private decoder output outside Git.
- Use synthetic loopback clients first. A native-client test requires the
  isolated guest, an external firewall destination policy, and packet capture;
  the native hooks alone are not a sufficient boundary.
- Do not substitute public Diarkis ticket commands 218-229 for the game's custom
  CSMS protocol. Command 219 is separately observed as the queue keepalive.

## Executable baseline

The active Ghidra program used for the initial pass is:

```text
Name: DRAGON BALL THE BREAKERS.exe
SHA-256: 048796521daae21f12bbeb39c02fb4148049139aaf6141854921255064f7370c
Format: Portable Executable (PE)
Language: x86:LE:64:default
Compiler: windows
Image base: 0x140000000
Ghidra: 12.1.4 with GhidraMCP 2.0
```

The RTTI descriptors for `ProtocolRequestCasualRoomCreate`,
`ProtocolResponseCasualRoomCreate`, and
`ProtocolNotifyCasualRoomOnMatchingComplete` exactly match the generated
headers. Their vtable addresses and boundaries also match, so the shared header
map is applicable to this executable. Continue validating each additional
address as it is used.

## Confirmed native findings

### Vtable resolution

Request vtables reviewed so far contain eight function entries followed by RTTI
data for the next vtable. Response/notification vtables reviewed so far contain
four function entries. Values such as `0x14143B690`, `0x14140A030`, and
`0x14140B630` are RTTI data, not virtual-function entries.

| Class | Vtable | Entry | Function | Status |
| --- | ---: | ---: | ---: | --- |
| `ProtocolRequestCasualRoomCreate` | `0x1411FF448` | 1 | `0x14078D4F0` | Confirmed JSON serializer |
| `ProtocolRequestCasualRoomJoin` | `0x1411FF490` | 1 | `0x14078E020` | Confirmed JSON serializer |
| `ProtocolRequestCasualRoomOpen` | `0x1411FF640` | 1 | `0x14078CE70` | Serializer candidate; decompile next |
| `ProtocolRequestCasualRoomMemberDataSet` | `0x1411FF568` | 1 | `0x14078F1E0` | Serializer candidate; decompile next |
| `ProtocolRequestCasualUpdateMatchedSdp` | `0x1411FF7F0` | 1 | `0x140790CE0` | Serializer candidate; decompile next |
| `ProtocolRequestCasualCreateConnectionRoom` | `0x1411FF6D0` | 1 | `0x14078B6C0` | Shared candidate; decompile next |
| `ProtocolRequestCasualJoinConnectionRoom` | `0x1411FF718` | 1 | `0x14078B6C0` | Shared candidate; decompile next |
| `ProtocolRequestCasualReportBattleFinish` | `0x1411FF760` | 1 | `0x14078C5B0` | Serializer candidate; decompile next |
| `ProtocolResponseCasualRoomCreate` | `0x1411D4A30` | 3 | `0x14055AD80` | Deleting destructor, not a parser |
| `ProtocolNotifyCasualRoomOnMatchingComplete` | `0x1411D5110` | 3 | `0x14055AC40` | Deleting destructor, not a parser |

A candidate's position in a vtable is not sufficient evidence for its behavior.
Confirm field operations, callers, and constants in the function itself. A
throwaway Ghidra project subsequently resolved the response metadata without
changing the active analysis project: entries 1/2 of the room-create response
vtable return `13000`, and entries 1/2 of the matching-complete notification
vtable return `12105`. The entry-3 parser-candidate labels were therefore wrong;
constructor/callback analysis remains necessary for field-level parsing.

### Room-create request, sub-ID 12000

The serializer at `0x14078D4F0` emits these JSON keys in this order:

```text
gameRule
userName
userRank
userRivalRank
appVersion
blockList
sdpData
natType
userIp
platformUserId
diarkisNatType
```

This independently supports the captured 12000 key set. Captures establish
`blockList` as an array and provide the nested `sdpData` shape. JSON member order
is recorded as static evidence but is not assumed to be semantically required
without a corresponding wire requirement.

### Room-join request, sub-ID 12001

The serializer at `0x14078E020` emits:

```text
roomId
roomKey
userName
userRank
userRivalRank
blockList
sdpData
natType
appVersion
userIp
resultList
platformUserId
isInvited
diarkisNatType
```

The key set otherwise agrees with the captured join request. One disagreement
must remain open: the executable string is **`isInvited`**, while the sanitized
capture table currently says **`isInvite`**. Check the original capture and build
before implementing this field; do not silently choose either spelling.

### CSMS request serialization

The client CSMS writer at `0x1405297B0` emits a five-entry MessagePack map in
this order: `title_cd`, `platform`, `user_id`, `id`, `data`. The title, user ID,
and data values are strings, while platform is numeric. In particular, `user_id`
is a string matching the 18-digit header UID, not an integer.

The managed codec also preserves the captured integer encodings: request IDs use
`CD` for the observed 16-bit values, and response/push IDs use `D2`. MessagePack-C#
would encode an unsigned 32-bit value as `CE`, so using `uint` directly is not
wire-compatible with the captured response format.

### Still unknown from native code

- response and notification field reads, validation, and callback targets;
- constructors' command/sub-ID metadata and the remaining request serializers;
- matched-SDP semantics and connection-room state transitions;
- orchestration order enforced by `CasualMatchingModule`,
  `MatchingServerManager`, and `MatchingSubModule*`;
- whether the `isInvited`/`isInvite` disagreement is a note error or build skew;
- live-client interoperability of the managed server.

## PR #5 baseline server gaps

The PR #5 head and diff established the following required work. These are the
baseline findings, not claims that every item remains open; the milestone results
below record what has subsequently been completed:

1. Restore `/dbtb-prd/{prefix}/{title}/api` compatibility while retaining current
   development routes, and add the captured queue-time HTTP endpoints.
2. Issue fresh matching-session SID/AES/IV/HMAC sets through
   `SessionKeyRegistry`; the matching handout still uses global configured keys.
3. Replace the old packet-state values with captured SYN 2, reliable DAT 3,
   ACK 4, retransmission 5, and FIN 7 behavior.
4. Restore zero-padded AES-CBC envelopes, HMAC-verified `plen=0` and
   under-reported-length handling, cleartext SID prefixes, and correct command
   payload framing without the extra clear-length field.
5. Restore init/heartbeat replies, NAT exchange, public-address reporting,
   unacked-DAT tracking, type-5 retransmission, batched ACKs, and FIN ACKs.
6. Connect per-peer fragment reassembly and outbound fragmentation to live UDP
   command processing.
7. Implement CSMS and all matchmaking/connection-room state rather than adding
   more hardcoded command replies.
8. Replace self-consistent test vectors with sanitized golden wire fixtures and
   multi-client interoperability tests.

The merged service's command-send path still accepts only a byte sequence even
though the datagram header supports 24 bits; remove that truncation during the
transport milestone.

## Implementation plan

### Milestone 0 - Establish the PR #5 baseline

Code/research tasks:

- create the implementation branch from the current PR #5 head;
- run restore, Release build, tests, and formatting on the untouched baseline;
- record the results and the final PR head SHA here;
- confirm the executable hash above before further native analysis;
- back up the Ghidra project before defining missing functions or vtable data.

Done when the clean PR #5 baseline builds and passes its existing suite, and any
pre-existing failure is recorded rather than attributed to new work.

### Milestone 1 - Restore captured HTTP and transport behavior (complete for synthetic loopback transport)

Implement the HTTP routes, matching key issuance, packet types, crypto,
bootstrap/heartbeat, NAT behavior, reliability, FIN acknowledgement, redirect
key carryover, and live fragmentation listed above.

Verification:

- golden codec vectors cover zero padding, `plen=0`, under-reported lengths,
  SID prefixes, tampering, truncation, and conflicting fragments;
- two independent synthetic clients complete bootstrap and heartbeat with
  different keys and sequence spaces;
- retransmission stops after batched ACKs, FIN receives the correct ACK, and a
  redirect probe preserves the SID/key set;
- captured-route HTTP replay reaches the expected handlers;
- no production command handler relies on packet length as a substitute for
  magic/type parsing.

### Milestone 2 - Implement and verify CSMS framing (complete for framing and synthetic fragmentation)

Implement command 12000 and 22000 client requests, server responses, and server
pushes. Include MessagePack envelopes, double-encoded JSON `data`, nested JSON
strings, UID/platform headers, exact lengths, and request-plus-1000 response
sub-ID mapping.

Verification:

- sanitized golden CSMS vectors round-trip byte-exactly;
- the fragmented 1502-byte ticket create and multi-fragment final roster pass in
  both directions;
- malformed framing, invalid lengths, and conflicting fragments fail safely
  without dropping the listener;
- the join spelling disagreement is resolved before that field is encoded.

### Milestone 3 - Implement the matchmaking room coordinator (complete for synthetic match assembly)

Implement 12000 create, 12001 invite/rematch join, 12002 keepalive, 12005 member
update, 12012 search preferences, and 12017 completion. Maintain shared room,
battle-room, connection-room, member-profile, and queue state.

Emit 13000-series responses and 12101, 12102, 12105, 12118, 12119, and 12120
pushes in captured order. Assign one Raider and seven Survivors, handle queue
keepalive command 219, and implement cancellation, disconnect, timeout, and
requeue cleanup.

Verification:

- eight synthetic clients reach a complete battle room;
- every member receives consistent role and final-roster data, including
  fragmented pushes;
- duplicate joins and stale-member cleanup pass;
- `get_connection_server_info` returns the assembled battle's binding rather
  than unrelated global state.

### Milestone 4 - Implement connection handoff and P2P (complete for synthetic connection rooms and relay)

Support redirect and no-redirect variants, 22000-series attach/report flows,
23000-series responses, 22100-series pushes, room commands 11, 14, 101, 102,
103, and 115, cmd-127 mesh setup, cmd-301 completion reports, and the captured
reliable/unreliable relay commands.

Verification:

- all eight clients attach to one connection room;
- redirect and no-redirect socket tests preserve the correct SID/key set;
- member leave/dissolution and missing-room behavior match golden evidence;
- reliable relay retransmits, unreliable relay does not, and non-members cannot
  read or inject room traffic;
- a soak run does not leave unbounded session, fragment, or retransmission state.

### Milestone 5 - Correlate HTTP lifecycle and validate the real client

Add `adjustment_data_manage/get_version` and
`season/get_selectable_stage`, then correlate battle start, results, member
results, priority consumption, and requeue with shared battle state.

Include the remaining targeted native research instead of treating the synthetic
implementation as proof of client compatibility:

- resolve room-create response parsing at `0x14055AD80` and matching-complete
  notification parsing at `0x14055AC40`;
- confirm remaining request serializers and command metadata where lifecycle
  behavior is uncertain;
- resolve the `isInvited`/`isInvite` disagreement against the original capture
  before relying on that field;
- use endpoint-specific response evidence for the two queue HTTP calls rather
  than inventing response shapes.

Before native validation, add an eight-socket protocol bot harness to
`ProtocolTests`. Drive the complete match lifecycle through the real encrypted
UDP path with independent SIDs, keys, user IDs, and sequence spaces. Include
valid, fragmented, duplicate, disconnecting, slow, and non-member profiles, plus
capture/replay with seven bot slots. A test-only `RequiredPlayers` override may
be used for one- or two-player smoke runs, but production and acceptance testing
must retain eight-player behavior.

Replay the harvested HTTP sequence before running the patched client in the
isolated guest. Compare live HTTP/UDP order with golden evidence and record every
unexplained difference. No official or unintended external destination is
allowed. Do not run the native client without an externally enforced firewall
policy and capture environment.

Done when login, queue, match setup, gameplay transport, results, and requeue
complete using only private infrastructure, the targeted native questions are
resolved or recorded with explicit uncertainty, and all synthetic and managed
suites pass. Synthetic replay alone does not complete the real-client milestone.

## Immediate native research queue

1. Define and decompile `0x14055AD80`; recover room-create response field reads,
   validation, stored offsets, and callbacks with address citations.
2. Define and decompile `0x14055AC40`; do the same for matching-complete
   notification parsing and dispatch.
3. Decompile the confirmed vtable-entry-1 candidates for room open, member-data
   update, matched SDP, connection-room create/join, and battle finish.
4. Inspect constructors and callers to recover command/sub-ID constants and
   object initialization; do not infer constants solely from class names.
5. Resolve the response/notification vtables for matched SDP, room data changes,
   connection-room creation, all-players-joined, and member updates.
6. Trace `CasualMatchingModule`, `MatchingServerManager`, and the relevant
   `MatchingSubModule*` classes to confirm state transitions and call order.
7. Resolve `isInvited` versus `isInvite` against the original capture and record
   the capture ID/frame and executable build.

Each completed item must update the confirmed findings or open-questions section
and identify any server fixture that can now be written.

## Verification commands

Run on the merged-main implementation branch for every code milestone:

```powershell
dotnet restore BreakerServer/ProtocolTests/ProtocolTests.csproj
dotnet build BreakerServer/BreakerServer/BreakerServer.csproj --configuration Release --no-restore
dotnet test BreakerServer/ProtocolTests/ProtocolTests.csproj --configuration Release --no-restore
dotnet format BreakerServer/BreakerServer/BreakerServer.csproj --verify-no-changes --no-restore
```

A passing suite proves only what its fixtures cover. Do not mark a wire milestone
done without the corresponding golden or multi-client check, and do not claim
live interoperability without the isolated real-client run.

### Milestone 0 result - merged PR #5 baseline

Verified on `matchmaking/restoration-main` at
`f6ee3068bb1930325cfad5655b5ece8425bc46aa` using the repository-local,
ignored `.sandbox-dotnet` SDK version 10.0.403:

- Restore: passed for `ProtocolTests` and its server dependency.
- Release build: passed with zero warnings and zero errors.
- Tests: all 39 passed; none failed or skipped.
- Format: reported pre-existing import-order findings in
  `Network/DiarkisUdpService.cs`, `Network/StunUdpService.cs`,
  `Services/ResponseCatalog.cs`, `Services/SessionKeyRegistry.cs`, and
  `Services/StarterDataStore.cs`. These files were left unchanged during the
  baseline task; formatting is not being reported as passing.

Milestone 0 is complete because the clean baseline builds and passes its tests
and the formatting result has been recorded explicitly.

### Milestone 1 result - captured transport restored for synthetic clients

Implemented on `matchmaking/restoration-main` using the captured protocol
structure and the historical Python peer's tested behavior:

- Added `/dbtb-prd/{prefix}/{title}/api` alongside the existing development
  route for game and news handlers.
- Matching handouts now issue fresh registered keys in wire order
  `SID, AES, IV, HMAC`; both UDP listeners resolve sessions through the shared
  registry.
- Replaced the legacy packet states with type-1 unreliable, type-2 SYN, type-3
  reliable DAT, type-4 ACK, type-5 retransmission, and type-7 FIN handling.
- Restored zero-padded AES-CBC, HMAC-verified `plen=0` and under-reported-length
  acceptance, client SID validation, and command bodies without an extra clear
  length field.
- Added per-SID 24-bit server sequence spaces, bounded deduplication, unacked
  tracking, 500 ms retransmission, batched ACK handling, and FIN ACKs carrying
  the server's next sequence.
- Restored init/heartbeat replies with the server-observed address, NAT and
  endpoint exchanges, directory responses, and the session-probe redirect.
- Connected client fragment reassembly and server fragmentation to live command
  processing.

Verification:

- Release build passed with zero warnings and zero errors.
- All 53 tests passed, including an independently generated AES/HMAC golden
  vector, crypto length edge cases, captured bootstrap/heartbeat behavior, two
  independent clients, retransmission and batched ACKs, FIN, redirect key
  carryover, and fragmented client init.
- `dotnet format` on `ProtocolTests.csproj` passed. The server-only format check
  reports only the four remaining baseline import-order findings in
  `StunUdpService.cs`, `ResponseCatalog.cs`, `SessionKeyRegistry.cs`, and
  `StarterDataStore.cs`; no new formatting finding remains in the changed files.

This completes the synthetic Milestone 1 exit criteria. CSMS, queue/room state,
and the queue-time HTTP response shapes remain later milestones. No native game
or live-client interoperability test was run.

### Milestone 2 result - CSMS framing and synthetic fragmentation

Implemented `Protocol/Diarkis/CsmsCodec.cs` with one strict codec for client
requests, server responses, and server pushes:

- Handles the 54-byte header, reserved bytes, 18-digit string UID, binary
  response platform, exact MessagePack lengths, and push-length prefix.
- Serializes request maps in captured order with string `user_id`, numeric
  platform, JSON-string `data`, `CD` request IDs, and `D2` response/push IDs.
- Validates header/map ID agreement, map shape, JSON objects, lengths, and
  request-plus-1000 response sub-ID mapping.
- Parses commands 12000 and 22000 on the live decrypted UDP path. A valid CSMS
  connection-room request is required before the session-probe redirect; invalid
  payloads are rejected without dropping the listener.

Verification:

- Release build passed with zero warnings and zero errors.
- All 59 tests passed, including exact request/response layouts, malformed IDs
  and lengths, a 1502-byte ticket create split into two fragments, a final
  roster push split into three fragments, and a fragmented CSMS connection-room
  request driving the real redirect path.
- `dotnet format` on `ProtocolTests.csproj` passed. The server-only check still
  reports only the four unrelated baseline import-order findings.

This completes Milestone 2 for framing and synthetic fragmentation. It does not
implement room semantics, encode the unresolved join-invitation field, or claim
native-client interoperability. No live game test was run.

### Milestone 3 result - synthetic eight-player match assembly

Implemented `Services/MatchmakingCoordinator.cs` and connected it to the live
CSMS/UDP path and HTTP connection handout:

- Handles 12000 create, 12001 invite/rematch join, 12002 keepalive, 12005 member
  update, 12012 preferences, and 12017 completion with shared player/room state.
- Emits ordered 13000-series responses and 12101, 12102, 12105, 12118, 12119,
  and 12120 pushes. Invite joins share and update the existing room roster.
- Assembles eight completed players, assigns one Raider and seven Survivors,
  emits role assignment followed by 64 targeted final-roster variants and one
  shared connection-room binding per player.
- Emits command-219 `Timeout` queue keepalives and removes duplicate, expired,
  disconnected, and requeued players from stale room/queue state.
- `get_connection_server_info` now requires the authenticated user's assembled
  battle and returns its binding with a fresh UDP key set.

Verification:

- Release build passed with zero warnings and zero errors.
- All 64 tests passed. Eight synthetic coordinator clients reach a complete
  battle, every member has consistent role/final-roster data, a generated final
  roster survives fragmentation, and the authenticated HTTP handout succeeds
  only after assembly.
- Invite/rematch join, duplicate create, expiry, disconnect, requeue, live UDP
  create/push/response order, and queue keepalive are covered.
- `dotnet format` on `ProtocolTests.csproj` passed. The server-only check still
  reports only the four unrelated baseline import-order findings.

This completes Milestone 3 for synthetic match assembly. Connection-room
commands, P2P, and native-client interoperability remain unverified. No live game
test was run.

### Milestone 4 result - synthetic connection rooms and P2P relay

Implemented `Services/ConnectionRoomCoordinator.cs` and integrated it with the
session listener:

- Handles 22000/22001/22002/22004 attach, practice, report, and leave flows,
  23000-series responses, and 22100/22101/22104/22105 pushes.
- Implements room commands 11, 14, 101, 102, 103, and 115, including the 52-char
  Diarkis room ID, member-list duplicate-entry quirk, member-left notifications,
  and missing-room rejection.
- Builds cmd-127 mesh records from each member's public/LAN endpoints and counts
  cmd-301 P2P completion reports per member.
- Relays cmds 19, 24, and 104 with validated room membership and recipient IDs.
  Game payloads remain opaque; cmd-104 preserves its reliable flag, while profile
  relays use unreliable datagrams without retransmission.
- Retains the redirect/no-redirect and SID/key-carryover behavior verified in
  Milestone 1.

Verification:

- Release build passed with zero warnings and zero errors.
- All 66 tests passed. Eight members attach to one connection room, exchange
  member IDs and mesh data, complete P2P reports, relay to valid recipients, and
  dissolve with shrinking rosters and final missing-room rejection.
- Non-members cannot inject room traffic. Live UDP connection attach emits the
  expected CSMS response/push sequence through the encrypted transport.
- `dotnet format` on `ProtocolTests.csproj` passed. The server-only check still
  reports only the four unrelated baseline import-order findings.

This completes Milestone 4 for synthetic connection rooms and relay. It does not
prove native-client interoperability or a long multi-peer soak. No live game test
was run.

### Milestone 5 progress - lifecycle replay and targeted research

- Added `adjustment_data_manage/get_version` and
  `season/get_selectable_stage` on both API route shapes. Offline TShark decoding
  with the supplied keylog confirmed `[0, 2]` for version and seven string-ID /
  localized-name stage pairs (`1000`, `1100`, `1110`, `1200`, `1300`, `1400`,
  `1500`). The selectable-stage implementation and regression test now match that
  response instead of the earlier provisional single-stage placeholder.
- Battle start now creates per-user state, result/member-result/priority calls
  require that state, and battle result clears it so the user can requeue.
- Added a synthetic HTTP replay covering queue calls, battle start, related
  result APIs, completion, and requeue. All 68 managed tests pass with zero build
  warnings; the test-project format check passes and only the four baseline
  server import-order findings remain.
- Corrected the earlier parser candidates: entries 1/2 return `13000` and
  `12105`, while entries 3 are deleting destructors. Constructor/callback
  analysis is still needed for field-level parsing.
- Reassembled and decrypted the invite request at `matchmaking data 3.pcapng`
  frame 1567851. It confirms `isInvited`, resolving the `isInvited`/`isInvite`
  disagreement. No account identifiers, session keys, or captured payloads were
  copied into this document.

Native-client validation is **not complete**. No externally enforced firewall
and capture environment has been established for this checkout, so no patched
client was run. Milestone 5 remains open for live validation.

## Findings log

### 2026-11-08 - New baseline and initial executable/header correlation

- Selected PR #5 head `22f49e8e35d2774457266d23fa8b7d542aaafb21` as the required
  implementation baseline and reviewed its merged UDP service and tests.
- Recorded target SHA-256
  `048796521daae21f12bbeb39c02fb4148049139aaf6141854921255064f7370c`.
- Confirmed exact RTTI descriptor and vtable agreement between the executable
  and shared generated headers for the initial room-create and
  matching-complete classes.
- Confirmed room-create serializer `0x14078D4F0` and room-join serializer
  `0x14078E020`, including their JSON key order.
- Resolved the next request serializer candidates and identified response and
  notification parser candidates `0x14055AD80` and `0x14055AC40`.
- Found the unresolved `isInvited`/`isInvite` schema disagreement.
- Confirmed that PR #5 is a cleanup baseline, not a transport or matchmaking
  compatibility implementation.
- No server code was changed, no managed test was run on the PR head in this
  checkout, and no live-client interoperability test was performed.

### 2026-11-08 - PR #5 merged and baseline verified

- PR #5 was squash-merged as `f6ee3068bb1930325cfad5655b5ece8425bc46aa`; its
  tree is identical to the reviewed PR head.
- Created `matchmaking/restoration-main` from the merged `main` commit.
- Installed .NET SDK 10.0.403 only in the ignored `.sandbox-dotnet` directory
  because the machine had no SDK on PATH.
- Restore and Release build passed with zero warnings; all 39 tests passed.
- Recorded five pre-existing import-order formatting findings without changing
  server code.

### 2026-11-08 - Milestone 1 synthetic transport completed

- Restored captured HTTP route shapes and fresh matching-session key handouts.
- Ported captured crypto, packet, bootstrap, reliability, redirect, FIN, and
  fragmentation behavior to the merged C# UDP service.
- Expanded the managed suite from 39 to 53 tests; all pass.
- Confirmed redirect key carryover with a real second listener and independent
  bootstrap/heartbeat state with two synthetic clients.
- Preserved the four unrelated baseline formatting findings and documented that
  no native live-client test has been performed.

### 2026-11-08 - Milestone 2 CSMS framing completed

- Confirmed from the executable that CSMS request `user_id` is a string and
  preserved captured `CD`/`D2` ID encodings rather than MessagePack-C#'s default
  unsigned `CE` encoding.
- Added strict request, response, and push codecs plus live CSMS validation.
- Added golden two-fragment ticket-create and three-fragment roster-push tests.
- Expanded the managed suite to 59 passing tests without changing room behavior
  or claiming live-client interoperability.

### 2026-11-08 - Milestone 3 synthetic match assembly completed

- Added the room coordinator, invite/rematch membership, queue lifecycle, role
  assignment, final rosters, and battle-specific connection binding.
- Eight synthetic players complete the battle-room flow with consistent roster
  data and one shared connection-room ID.
- Live UDP create/push/response and queue keepalive paths are covered, along
  with the authenticated connection handout.
- Expanded the managed suite to 64 passing tests; no native game test was run.

### 2026-11-08 - Milestone 4 synthetic connection and P2P completed

- Added connection-room attach/leave, member and mesh commands, P2P completion
  bookkeeping, and membership-checked opaque relay.
- Eight synthetic members complete the connection lifecycle with shrinking
  rosters and missing-room rejection.
- Live UDP connection attach and non-member injection rejection are covered.
- Expanded the managed suite to 66 passing tests; no native game or long soak
  test was run.

### 2026-11-08 - Milestone 5 synthetic lifecycle progress

- Added queue HTTP routes, shared battle lifecycle state, and requeue behavior.
- Corrected the response/notification vtable metadata and rejected the earlier
  destructor/parser assumption.
- Expanded the managed suite to 67 passing tests. Native live validation and the
  two provisional queue response shapes remain open.

### 2026-11-08 - Capture-backed queue and invitation confirmation

- Used the supplied TLS keylog only as an offline TShark input; no key material
  or account payloads were committed.
- Confirmed version `[0, 2]` and all seven selectable-stage ID/name pairs, and
  updated the implementation and tests to match.
- Reassembled the fragmented invite at frame 1567851 and confirmed `isInvited`.
- Expanded the managed suite to 68 passing tests. Native-client validation and a
  long soak remain open.

### 2026-11-29 - Native client in an AppSandbox VM, protocol harness (M2a)

Branch `matchmaking-new`. Game Ver.1.9.1.002 (Steam build 20301410) with the team
DLL, server and game both inside a VM on loopback; no Steam client or account.

- Bots-mode casual queue confirmed with the real client: 12000 -> 13000,
  12012 -> 13012 + 12101, 12005 -> 13005 + 12101 + 12120, 12017 -> 13017 +
  12118, 12102 pages, 12105, 12119, then `battle/get_connection_server_info`
  and `battle/start`. The M2a harness (`ProtocolTests/Harness`) plays the same
  sequence with synthetic clients.
- Error 320001603 "the battle did not start. Startup information is not
  genuine" = no Raider in the 12105 role list. The client treats the Raider
  entry as the match host (sub_140806780 / MatchingSubModuleMatching). Bots
  mode only works because the DLL (`casual_bots=1`) makes the survivor host.
  Real-player matches need exactly one Raider (role 10).
- First launch of a new save: "adjust settings?" prompt, studio logos, intro,
  title (Start Game), privacy policy, data-usage consent (`sys/agree_kpi`),
  cutscene, character creation (A/D picks a body type, Space confirms, Enter
  finishes), prologue (skippable from the M menu, F). `sys/kpi` events start
  after consent.
- Declining the privacy policy (Esc) poisons that SteamID: every later Start
  Game shows NETWORK ERROR right after `battle/get_stun_server_info`, even
  with the local save deleted and a fresh server process. Tooling never sends
  Esc before consent is accepted.
- Local saves (`SaveGames\<accountId>\play.dat`) are encrypted (8 bits/byte of
  entropy) and bound to the account's userId; a save copied to another SteamID
  is rejected and the game starts character creation.

### 2026-11-30 - D1: do host-added bots sync in a casual match? (static pass)

Text sources only; no game run, no exe analysis. **Answer: UNKNOWN overall; LIKELY no for literal host-only
adding.** Bot slots are made locally per client and nothing read replicates a slot to peers. The game's own
practice model (LIKELY) is "every client makes the same bot slot, the session host owns it": test that first.

PROVEN
- DLL bots are local memory writes, no network call: `steam_api64/PracticeBots.cpp` `LobbyStartDetour` (hook of
  GamePhaseLobby `sub_14067B260`, l.2026-2114) runs on every client with practice or `casual_bots=1` (gate
  l.2037-2038, no host check); `AddSurvivorBot` (l.1973-2009) = `sub_1408C0B70(slots, i, 0, 100)`, role 0,
  control 1 (fixed, l.1981), AI mode 6, owner +0xD00 = `sub_140C60F70()`, name; Raider = original
  `sub_1408BF360(slots, 7, sub_140C60F70(), sub_140C60FD0(1,0), 0)` (l.2068-2083). Today every client adds bots.
- The slot owner gates interactions: DLL bots with owner -1 could not finish revives/boxes; owner = host slot
  as `sub_1408BF360` does fixed it (live 2026-11-16, decomp `docs/prompt_log.md` l.5685-5703).
- Practice rooms are multi-human: 33001 PracticeRoomJoin, 32101 member list, 32026 "practice host only" rule
  change pushed to the room as 32126; the 33001/32126 handlers (0x140815910, 0x14080EA30) copy rivalBot /
  normalRule / coolDown into game +0x29..+0x2B on joiners too (decomp `docs/protocol/MATCHMAKING_PROTOCOL.md`
  section 12; prompt_log l.423-425). Solo practice: Raider bot control 1, AI local (breakers logs "taken slots").
- No native casual bot path: the lobby adds "RAIDER BOT" only when practice +0x28 is set (prompt_log l.426,
  838-839). The 12105 role list must hold only P2P peers: bots in it made the client wait for their connection
  data (live 2026-11-11, `DiarkisUdpService.cs` `TrialRoleList` comment l.896-899). The "eight players" check is
  the Trial Match menu only (`MenuMatchCasual` sub_1409C0070, same file l.674-676).

LIKELY
- Each client fills its own 8-slot table in its lobby phase; in a multi-human practice room every client adds the
  same Raider bot in slot 7 with owner = session host (`sub_140C60F70`: host member index when the session is
  valid, else local slot; prompt_log l.5687-5688), so only the host's copy is "controlled here". Reason: the lobby
  runs per client and its inputs reach every member.
- Host-only adding therefore leaves non-hosts with no slot, so no character (spawn `sub_140324820` /
  `sub_1406622F0` read the local slot table, prompt_log l.845, 1500).
- `sub_1408BE6B0` "controlled here" = control 0, or control 1 and owner == local slot +0x66B8 (prompt_log
  l.5581, not byte-matched); character +0x1FC 0/1 here, 2/3 remote (`sub_1402069C0` / `sub_140206DE0`, l.4927).
- Player slot index = session member index: the host's lock cleanup `sub_140263D00` releases player i's locks
  when session member i is gone (`sub_140B8D3C0(session, 0, i)`, 98.4% reconstruction, l.5592-5596). Risk: an
  online bot slot has no session member, so the host may drop its revive/interaction locks.

UNKNOWN
- Whether the host sends state of AI characters it owns. `PacketPlayerLocation`, `PacketPlayerState`,
  `PacketSessionPlayerInfo`, `PacketInitialSpawnInfo*`, `NetEventBattleSpawn` are RTTI names with matched
  writers only; senders and handlers are unread.
- What sets bot control 1 vs 3 (prompt_log l.840 "bot: 1 or 3"; candidate a4 of `sub_1408BF360`), and whether a
  non-host copy with control 1 runs its own brain (AI attached for 0/1, `sub_14057B780`) and drifts.

Runtime experiment (needs A3 + C: two real clients in one P2P match, human Raider = host)
- Log-only DLL diagnostic that also runs with `casual_bots=0`: at lobby start the 8 slots (present, role,
  control +0x40, owner +0xD00, kind, name), `sub_140C60F70()` and local slot; every 2 s a handle-table scan
  (class Mob/BattleRival, slot +0x1F4, +0x1FC, position +0x60) with wall-clock time. The existing
  "control +0x1FC" line is not enough: it only fires from a local AI update.
- Arm 1, host-only: VM1 Raider `survivor_bots=2`, VM2 Survivor none. Synced = VM2 has those slots and Mob
  characters whose positions track VM1's within ~1 m at the same times, "SURVIVOR BOT n" on both briefings.
  Not synced = no slot/character on VM2 (or a crash/desync on packets for that slot).
- Arm 2, both add the same bots (same slots, owner, names). Host-driven = VM2 copies follow VM1 positions;
  local-only = they drift within seconds. Repeat with control 3 on VM2.
- pktmon on both VMs: VM1->VM2 P2P bytes/s with 0 vs 2 bots; screenshots on both at the same moment.

Fallback options (for the project lead; none chosen)
1. All clients add the same bots, host owns them (server sends slot/name/look/seed to every client; non-hosts
   control 3 or no brain). Small DLL change, matches the game's model; works only if the host sends AI state
   (Arm 2), and the lock-cleanup risk above must be checked. Degraded form: every client runs its own bots
   (no sync needed, but each screen sees different bots).
2. Bots as real players: extra game copies (multi-instance, `auto_instance_steamid`) whose local player is
   driven by the DLL AI. Uses the proven human sync path; costs one game process (GPU/RAM) per bot.
3. Drop bots for the MVP (humans only): simplest, LIKELY runs, but changes the MVP goal.

### 2026-11-30 - A5: can one VM run two game copies?

**Answer: NOT SETTLED, leaning no (1 attempt in `breakers-vm1`, 8 GB, GPU-PV; the repeat was blocked).** Copy A
(test1) reached the lobby. Copy B, launched with copy A still running, hung before the engine started and could not
be killed. Nothing showed a refusal by the game. Until a repeat shows otherwise, assume 1 copy per VM.

Static (DLL source, `steam_api64/SteamIDManager.cpp`, `SteamConfig.cpp`, `Logger.cpp`)
- The DLL allows several copies. The slot is the first free named mutex
  `Local\BreakersRevivedSteamIDSlot_<configured steamid>_<1..16>`. The mutex is per session and is keyed by
  the *configured* ID, so the effective ID is `ini steamid + slot`. The ini is read once, at DLL start.
- Slot mapping, either of:
  - (a) Before each launch, set the ini `steamid` to that copy's account minus 1. Every copy then takes slot 1
    of its own base, and the existing accounts work (test1 …02 needs ini …01, test2 …04 needs ini …03). Launches
    must be staggered: write the ini only after the previous copy has logged `SteamIDManager initialized`.
  - (b) Keep one ini value and give the second copy an account at base+2. Today's accounts are spaced by 2, so
    with ini …01 the second copy would come up as …03, which has no account.
- The copies share one `BreakersRevived\Logs\BreakersRevived.log`. `Logger::Init` truncates it, so copy B wipes
  copy A's log. They also share one ini (bot settings can't differ per copy).
- Single-instance checks: not determined. The DLL source has no such check (string search only). The exe was not
  analysed. There is an `EasyAntiCheat` folder; no EAC process was running, and a name-filtered driver query
  matched only DXGKrnl, vmbus and VMBusHID.

Live (`F:\sandbox\runs\20261130-022039-a5\`)
- Copy A: `play.ps1 -Account test1 -Until lobby` reached the lobby (`copyA\02-lobby.png`,
  `01-copyA-lobby-idle.png`). The DLL logged `id=76561199900000002 configured=…01` (`copyA\BreakersRevived.log`);
  `copyA\server.log` has `user/auth accepted numericId=76561199900000002`. Copy B's process facts below are
  copied by hand into `notes-transcribed.txt`.
- Copy B: ini set to …03, test2's golden save restored, `RunBreakersGame` started
  (`02-copyB-launched.png`: no window).
  - The process stayed at 1 thread, 40 MB private and 0 CPU, with its main thread in `ExecutionDelay`. The DLL
    had loaded: it truncated the shared log and took slot 1 of base …03.
  - No server request came from it.
  - Killing copy A did not unblock it.
  - `Stop-Process` left it as a zombie (`HasExited=True`, 193 handles). Only a guest reboot cleared it.
- Control: a single copy started while the zombie still held slot …03_1, and it came up as **…05** (slot 2;
  `control-single-copy-test2.txt`). This confirms the slot logic. …05 logged in on the server (`user/auth
  accepted numericId=76561199900000005`). No input was sent. It was killed about 25 s after launch; its screen
  and any save folder were not checked.
- After the in-guest reboot (`Restart-Computer`), screenshots timed out, and a single copy started but never
  logged in (`trial2-copyA\`). The API stop that followed force-stopped vm1, and then the AppSandbox API stopped
  answering. The repeat attempt could not run.

Resources (one copy, lobby; `measure-1copy.txt`)
- Guest: 8141 MB total, 4242 MB free; commit 5766 of 10061 MB. The game used 2598 MB private and 667 MB working
  set (88 MB when minimized). Two copies would need about 5.2 GB private in an 8 GB guest: tight even if it worked.
- GPU: the guest `GPU Engine` counters have no instance for the game PID (GPU-PV). Host `nvidia-smi`: 38-40 %
  utilization, 2.36 GB of 12.3 GB, which includes vm2 and the host desktop. No frame rate was measured.

Untested: two copies in one match (P2P, whether an unfocused copy keeps ticking). Cause of the hang: UNKNOWN. The
process could not be terminated, which suggests a kernel-side wait, but no stack was captured.
Repeat run:
- After any boot, wait for "GPU copy complete" in `appsandbox.log` before launching.
- Launch A to the lobby, then B with ini = account - 1.
- If B hangs, capture the thread start address and creation time (e.g. procdump/Process Explorer).

### 2026-11-30 - C1: the live 22000 is a GameMessage frame; players mode moves off CsmsCodec

**Answer: the real client's connection-room request (22000) uses the same `GameMessage` frame as 12xxx, so
`CsmsCodec` cannot read it.** Players mode now parses 22xxx with `GameMessage` on the session listener, and the
harness attaches 2, 4 and 8 clients to one room (`PlayersMode_NClients_AllJoinOneConnectionRoom`).

Live evidence (bots-solo run `F:\sandbox\runs\20261129-224706\server.log`, lines ~1298-1362; the client was the
match host, because in bots mode the DLL makes the survivor host)
- After `battle/get_connection_server_info` the session listener received cmd 0x55F0 (178 bytes). The bots-mode
  handler parsed it as a `GameMessage`: `id=22000 serial=24 data={"connectionRoomId":"<12105 battleRoomId>"}`.
  The host sends the 12105 `battleRoomId`, not the 12119 `connectionRoomId`; in that run 12119 arrived only after
  `battle/start`.
- Reply 23000 `{"status":0,"diarkisRoomId":"<battleRoomId>-conn"}`, then push 22100 `{"roomMemberList":[{"userId"}]}`
  (no `status` key). The log line says "42100" because the string is hard-coded; the id sent is 22100.
- Then: RoomRegister (cmd 115, version 1; answered status 1, empty payload), 22004 `{connectionRoomId, sdpData}`
  answered 23004 `{"status":0}`, cmd 103 (42 bytes) and cmd 127 (1 byte), both unanswered, then `battle/start`.
  Right after `battle/start` the client closed its matching-listener session (the one that sent 12017).
- No redirect (0x0002) was sent, and the client did not need one.

Why `CsmsCodec` failed: `CsmsCodec.ParseCore` wants an 18-digit ASCII user id at offset 14, zero bytes at 32..46
and the value 24 at offset 46. The live header has the 32-character login token at 14..46, and offset 46 is the
request serial (24 above, 25 and up in the harness). Every live 22000 in players mode threw, and the client got no
reply.

Server behaviour after C1 (players mode, session listener)
- 22000 (host) and 22001 (others) are treated alike. The room is the match group's room, so either id in
  `connectionRoomId` is accepted; anything else is logged and the group's room is used.
- Every member gets the same `diarkisRoomId` (`<battleRoomId>-conn`). 22100 goes to every member once the last human
  has attached (the client sends 22004 only after 23000 and 22100).
- A 22xxx from a player with no match and no room gets the bots-mode single-player answer.
- Every frame reuses its target's latest 22xxx header (user id, serial), on command 22000 with status 1.

Not covered: the non-host's 22001 body is unproven live (the harness non-hosts send the 12119 `connectionRoomId`).
The real-client check is E1.

### 2026-11-30 - E0: first real 2-player runs

Two humans (vm1 Raider = host + server, vm2 Survivor), no bots. Two findings, both fixed on branch `mm-e0`.

**1. A non-host given 22100 before the host's SDP gives up.** Server behaviour after C1 sent 22100 to every member
when the last human attached.
- Before (run `F:\sandbox\runs\20261130-095711`): the non-host (22001 joiner) got 22100 with its 23001, sent 22002
  `{isInterrupted:1}` within ~0.5 s, left (12002) and showed error 320001612 "Failed to connect to room members". It
  never sent a session-room command.
- After (run `F:\sandbox\runs\20261130-103307`, env-flag experiment `BREAKER_E0_DEFER_ALLJOINED=1`): the host (the
  22000 sender) got 22100 on the last attach; the non-host got the host's SDP as 22104 (C2 forwarding) and then
  22100, only after the host's 22004. The non-host stayed and went on into the P2P session layer (session-room
  cmd 104).
- Decomp basis: breakers decomp `scripts/network/steps_read_in_full.md`, Matching states 4-6: the non-host needs
  the host's `p2p_room_id` (in the host's 22004 `sdpData`) once 23001 and 22100 have both arrived.
- Now the server behaviour: 22100 to the host on the last attach; to each non-host right after its 22104 for the
  host's first 22004 once all humans are attached. A non-host that attaches after the host's 22004 gets the stored
  host SDP as 22104 with its reply (and 22100 when all have joined); a re-attach gets both again. A non-host's own
  22004 is forwarded and releases nothing. A room with no 22000 attacher keeps 22100 to all on the last attach.

**2. The live room message (cmd 104) has a short room id with no length prefix.** Run
`F:\sandbox\runs\20261130-104027`, vm1 `server.log` lines 845-853: the non-host's 104 (110 bytes plaintext) threw
"Invalid room-message recipient block" because `RelayMessage` assumed the Nov-08 synthetic 52-character room id
(block length read at offset 53). Live layout:
- byte 0 = reliable (1);
- the room id as ASCII with no length prefix: `1dc32a7589734b95-conn` (21 bytes, `<battleRoomId>-conn`, the
  23000 `diarkisRoomId`);
- a 4-byte big-endian recipient-block length (0x24 = 36);
- the recipients, each a 4-byte BE length + ASCII: one 32-character login token (the host's);
- the message: the remaining 48 bytes (110 - 1 - 21 - 4 - 36).
- Now the server reads the room id after byte 0 (the live `<battleRoomId>-conn` or the legacy 52-character id), then
  the block and the message; an unknown room id is rejected. The push to each recipient is unchanged (cmd 104,
  `U32(len) + message`, sender's reliable flag); whether the client accepts it is the next live rung.
- Commands 103, 19, 24 and 127 (and the 127 mesh push) still assume 18-character uids and the 52-character room
  id: plan task C6.

**Room pushes need version 1 (rea + Ghidra 12.2 in breakers-re, team project = this exe, SHA-256 match).**
- Run F:\sandbox\runs\20261130-111153: the server relayed the non-host's 104 to the host, the host ACKed each copy,
  and never answered; the non-host retried 3x, then failed with 320001612.
- `FUN_140d8d800` (the room push dispatcher) runs its `switch (command)` only when the push's version is 1. Its cases
  include 0x67 -> `FUN_140d8a250` (103 broadcast), 0x68 -> `FUN_140d8a630` (104 message) and 0x7f -> `FUN_140d93f40`
  (127 P2P sync). `rea xrefs` shows `FUN_140d8a630` has no other caller, so a version-0 push is ACKed and dropped.
  The server sent 103, 104 and 127 as version 0; they now go as version 1 (`RoomPushVersion`; test
  `RoomMessage_LiveLayout_RelaysToTheNamedRecipient` asserts it).
- The 103 and 104 handlers both split the payload into a bytes list. Items that start with the 4 bytes at
  `DAT_14128fe3c` (`FUN_140da6ee0`; the decomp notes say `0C 0A 0F 0E`) go to the RPC listener; others raise
  "member message" (104, `FUN_140d96d70`, listener +0xb8) or "member broadcast" (103) with the raw item bytes; no
  sender id is read at that layer. Our 104 payload (one item = the message) has that shape.
- The client's Diarkis command-name table (`FUN_140da1470`, rea): 1 TcpHeartbeat/UdpEcho, 2 Reconnect, 3 UdpPing,
  4 ClientKey, 10 RoomIncrementProperty, 11 RoomGetMembers, 12 RoomMigrate, 13 RoomGetNumOfMembers, 14 RoomOwnerChange,
  18 RoomRelay, 19 RoomRelayProfile, 20 RoomMigrateComplete, 23 RoomRelayTo, 24 RoomRelayToProfile, 100 RoomCreate,
  101 RoomJoin, 102 RoomLeave, 103 RoomBroadcast, 104 RoomMessage, 106 RoomJoinRandom, 107 RoomUpdateProperties,
  108 RoomGetProperties, 109 RoomGetOwner, 110-114 Group*, 115 RoomRegister, 116 RoomFindByType, 117 RoomReserve,
  118 RoomCancelReserve, 120 FieldSyncInit, 121 FieldSync, 123 FieldDisappear, 125 RoomChat, 126 RoomChatLog,
  127 RoomStartP2PSync, 128 RoomObjectSync, 129 RoomObjectUpdate, 130 RoomPropertiesSync, 200-225 MatchMaker*,
  301 RoomNotifyP2PConnectCompleted, 303 UdpRequestHolePunch, 304 UdpNotifyHolePunchDone, 305 UdpCheckNATType,
  700-702 DirectMessage*, 800-807 Session*. Mismatch with our server: inbound 103 is RoomBroadcast, not
  "RegisterMemberId" (ConnectionRoomCoordinator `RegisterMemberId`); 127 RoomStartP2PSync is left unanswered, while
  the decomp notes (`diarkis_room_commands.md`) say each 127 must be answered with a 127 push (keys + addresses) to
  every member. Plan task C6.
- Run F:\sandbox\runs\20261130-121903 (version 1): the host ACKs each 104 and still does not answer. The next question
  is what the game does with a member message (the subscriber of the +0xb8 event), and whether the item must carry
  the sender.

**P2P bootstrap (branch `mm-e0`; client side: breakers decomp `scripts/network/diarkis_room_commands.md`).**
- 2026-11-30, heartbeat (cmd 1): bytes 0-7 are now read as the client's clock whatever they are (bytes 4-7 =
  `A2 01 00 00` since 21 Nov 2026, so the old `A0 01 00 00` "InitMarker" check never matched and no address was
  stored); any bytes after them are a text list of the client's LOCAL addresses. The session stores them plus the
  `ip:port` the server sees (the text of its heartbeat reply), and the connection room gets both
  (`SetEndpoints`, on attach and on every later heartbeat). The reply echoes all 8 time bytes as received. Test
  `PlayersMode_Heartbeat_StoresTheServerSeenAndLocalAddresses` (red before: the reply echoed `A0`, not `A2`).
- 2026-11-30, 127 RoomStartP2PSync: no response; each inbound 127 sends the 127 push (version 1, status 0xFF,
  reliable) to every member, sender included: a bytes list with one item = 48 random bytes per room (AES key, IV,
  HMAC key; reused for later pushes) + pairs (32-char user id, Base64 of [server-seen `ip:port`, local addresses...]).
  Members with no server-seen address are left out (warning). The old `BuildMesh` (48 zero bytes, 18-char ids,
  `127.0.0.1:0`, sent to the 103 sender only) is gone. Tests `StartP2PSync_*` and harness
  `PlayersMode_StartP2PSync_PushesEveryMembersAddressesToEveryMember` (red before: no push at all).
- 2026-11-30, 103 RoomBroadcast (was mis-read as "RegisterMemberId", which required exactly 69 bytes; the live 103
  was 42 bytes and threw): body `[reliable][room id ASCII, no length][message]` (live `<battleRoomId>-conn` or the
  legacy 52-char id); no response; every OTHER member gets 103 (v1, 0xFF, the sender's reliable flag) with
  `U32(len) + message`. No echo to the sender (unknown whether the official server sent one). Tests
  `RoomBroadcast_LiveRoomId_PushesTheMessageToTheOtherMembers` (red before: "Invalid member-ID registration") and
  `RoomBroadcast_UnknownRoomId_IsRejected`. Still on 18-char uids: 19 and 24 (plan C6); cmd 11 too.

**Live after the three fixes (run F:\sandbox\runs\20261130-132909, build 87d13fcf62c2).** The heartbeat now gives
both clients' addresses (`client addresses seen=<vm2 tailnet ip>:55511 local=[..., 192.168.42.3:55511]`). One matching
heartbeat list was "unreadable" (56 bytes: two valid entries, then 11 bytes `FF`): the parser should stop at the
first bad entry instead of rejecting the list. Otherwise unchanged: the non-host sends 104 x3, nobody sends 127, 1612.

**Why nobody sends 127 (rea).** `CSessionDiarkis` slot 12 `FUN_14054c860`: if the session is running and
`members_present() == members_expected()` (vtable +0xa0 vs +0xa8) and not done before (+176), it sets +176 and sends
127 (`FUN_1405076e0`), unless +232 is set. The bots-solo run sends 127 (1 of 1); with two players the host never
reaches 2 of 2. What the session counts as "present" is the open question.

**Experiment: 101 RoomJoin push (run F:\sandbox\runs\20261130-133710, env `BREAKER_E0_MEMBER_JOIN_PUSH=1`).** The
client's 101 push handler `FUN_140d91a70` (version 1) splits a bytes list and raises "member join" per item
(`FUN_140d968f0`, room listener +0xa0). The server pushed 101 after the non-host's 22001: to the host (item = the
non-host's 32-char token) and to the non-host (item = the host's token). No change: no 127, same 1612. So either the
item is not a bare user id, or "present" is counted another way. Next lookup: the game's `DiarkisRoomJoinEventArgs`
handlers - lambdas `lambda_bf0ff081...` (type info 0x14172c0e0, next to the CSessionDiarkis RTTI, so likely the
session's own), `lambda_9625aa57...` (0x141779de0), `lambda_6035abee...`/`lambda_b35c065e...` (0x141725400,
0x141726440). Follow type descriptor -> complete object locator -> vftable -> `_Do_call` to the lambda body and read
what it takes from the event args. The experiment code stays in `ConnectionRoomCoordinator.MemberJoinPushes`, off by
default (removed later the same day: not needed).

**The session join module's Diarkis handlers (rea, same day).** `rea read-bytes` reads vftables: the functor vftable
for `lambda_bf0ff081` is 0x1411d4850 (`_Copy`/`_Move` 0x140557c40, `_Do_call` 0x140557e20). `_Do_call` is a
RoomJoin RESULT handler: on success copy +0x90 to +0x110 (keep the room id); else state 3, error 6. It is registered by
`CSessionDiarkisJoinModule` init `FUN_140556a60` together with three more on the same Diarkis room object:
RoomCreation (`lambda_5267b23b`, `FUN_140557550`), RoomJoin (`lambda_bf0ff081`, `FUN_1405576b0`), RoomGetOwnerID
(`lambda_7d155096`, `FUN_140557600`) and RoomPayload (`lambda_f72fab9b`, `FUN_140557760`). So the P2P session layer
is built on plain Diarkis room operations: 100 RoomCreate, 101 RoomJoin, 109 RoomGetOwner (results) and room
payload (messages). Live, the non-host sent only 104 RoomMessage (x3) and the host 115 RoomRegister; no 100/101/109
was ever sent. Next: decompile the four `_Do_call`s (read each functor vftable with `rea read-bytes`, slot 2) and the
join module's update to see which call it makes first and what result or message it waits for after the 104s.

**Runtime trace, and the cause of 320001612 (2026-11-30, Ver.1.9.1.002).** `steam_api64\SessionTrace.cpp`
(`session_trace=1` in steam_config.ini) hooks, log-only: the room push dispatcher `FUN_140d8d800`, the response
dispatcher `FUN_140d8def0`, the member-message raise `FUN_140d96d70`, the CSessionDiarkis 127 check `FUN_14054c860`,
and the member numbering `FUN_140546ed0`. Run `20261130-142553`: the host got the non-host's 104 three times, raised
as a member message, and the 48-byte session packet began with 8 zero bytes. The session handlers (functor vftables
0x1411d4338..0x1411d45d8, decompiled with rea) send a member message to `FUN_14054f640` -> `FUN_14054f6f0`, which
drops the packet when its first 8 bytes equal the session's own number (+0xd8) and else looks the sender up in 8
member slots (+0x2f0, stride 0xa0). The own number is `FUN_140546ed0(user id)` = `stoull(id)` when every character
is a digit, else **0**. Our login tokens were 32 hex characters, so both clients numbered themselves 0: the host
took the non-host's join messages for its own echo and never answered. `p2p_uid` in the SDP is that token (`pf_uid`
is the SteamID). The official ids were 18 ASCII digits (legacy `CsmsCodec.ValidateUserId`; 18 chars in the 32-byte
header field, zero padded). Fix: `AccountTokenService.TokenFor` = 18 decimal digits from the HMAC, first non-zero
(test `AccountTokenIsEighteenDigitsTheP2PSessionCanNumber`). Saves are tied to the token, so the duo accounts were
recreated (`duo-r` 76561199900000012 on vm1, `duo-s` ...014 on vm2).

**First real two-player match (run `20261130-145910`).** With 18-digit tokens the trace shows real member numbers
(two 18-digit numbers, one per client). The host answered the non-host's join with a 224-byte session message
plus a 103 broadcast, both clients sent 301 (RoomNotifyP2PConnectCompleted), the host (Raider) alone called
`battle/start`, each client uploaded its ghost player, and both screens show the match: vm1 as Cell (Larva) with
vm2's SURVIVOR marker, vm2 in West City with the Raider's health bar. The server relayed only 4 room messages, all
before the battle: gameplay ran peer to peer over Tailscale. That run still had the proactive 127 experiment on;
run `20261130-152832` passed every rung 3/3 with it, and run `20261130-154658` passed with it OFF: the client sends
its own 127 and the server's normal 127 push is enough, so both experiments (101 member join, proactive 127) are removed.
### 2026-12-07 - E1: the end of a match, the results and the way back to the queue

Runs `20261207-014934` (both players idle) and `20261207-022644` (first match played to its end: 15:00 clock, both
results sent). Function addresses are game Ver.1.9.1.002.

**Idle players.** After about 2 minutes without input the game itself removes the player: 22003 (ReportAFK), then
dialog 320572500 "You remained idle for too long", and no `battle/result`. The server's `{status:0}` at 23003 is
accepted and does not prevent it. Automated clients have to move.

**Order at the end.** Host: `battle/start`, then FIN on its matching session. At the end each client sends 22002, then
`battle/result`, then polls `battle/get_battle_member_result_list` about once a second for up to 10 s, then RoomLeave
twice and FIN on the session listener. It then asks for the matching server again and, with no input in between, sends
12001 with its old roomId and an empty roomKey. The Survivor's matching FIN never reached the server, so its old
session stayed open for the whole match.

**INVALID BATTLE** comes from our `battle/result` reply, not from the member list. `sub_140437B10` sets the flag (+0x6B2)
when `sub_14043C1E0` finds reply field 6 (the player's own score list, reply +0x1E8) empty or holding only
`category_zero_reward`; `sub_140437500` then shows the message. We sent an empty list.

**Member results.** Args `[battleId]`; official reply `[0, [[userId, 0, 0, [[category, points], ...]], ...]]`, one entry
per member. `[userId, -1, -1, []]` also occurs. `sub_14043E7C0` keeps asking while a member has no categories, and after
10 s marks that member as having no result, so the -1 entry works as "not in yet".

**Scores (E3).** `battle/result` args: `[battleId, role (1 = Raider), Raider id, 2, counts, challenges, ...]`. Counts and
challenges are JSON, encrypted by `sub_14043A290`: AES-128-CBC with PKCS7, a random IV in front, base64url without padding.
The key is 16 fixed bytes in the game file (`DAT_1411C23B0`); it is not in this repository, set it as
`Breaker:BattleResultKey` (32 hex digits). The counts (`sub_14043A560`) are numbers of things done, not points:
`{"result_survivor_lose":1,"result_set_launch_key":2,"result_distance":5934,...}`.
- Points per item, limits: `data/Common/RuleCsv/VsRival/resultSettings.rsg` (names encrypted with another key; matched by
  order, name length, shared name prefixes and the official results). Tie order: `resultMedalCategory.rmc`. Medals:
  `resultReward.rrd`, from 200 / 150 / 100 / 0 points.
- A category is the sum of its items, rounded up (5934 x 0.03 = 178.02 -> 179). `category_result` is the best outcome only.
- The reply has `category_result` and the four best categories of the role (`sub_14043C260`), filled up with zeros.
- Checked: three official requests give exactly the official lists. One official Raider list (150 = 3 x 50 for
  `result_escaped_raider_win`) fits the table, but its counts are not known.

**Error 320422601 after the match.** The 13001 reader (`sub_140795BB0`) rejects a status 0 without `roomId`, `roomKey`
and `roomData`; we sent only `{status:0}`. 2601 is created in one place, `sub_14080D010`: the game dropped its matching
connection, tried to reconnect and failed. Both clients acknowledged the bare 13001, asked for the matching server and
closed the session. The step from the rejected reply to the reconnect was not traced.

Runs `20261207-032541` and `20261207-040716` (both played to the end; results accepted, both clients back in their rooms;
the Survivor queued again in the second, the Raider got NETWORK CONNECTION ERROR in both).

**A Raider has no waiting room.** Choosing Raider creates the room and starts matchmaking without a further key. The
matching module keeps the choice in +0x95C (2 = Raider, 3 = Survivor, both seen live) and `sub_140804A40` then sets
+0x961, "drop the room" (live: 1 for the Raider, 0 for the Survivor). After a match the lobby setup (`sub_140675B90`,
state +0x314) rejoins the room (0x13), and at 0x15 leaves it again when +0x961 is set: 12001, 12012, 12002. The Raider
ends in the plain lobby and has to choose its role again; the Survivor stays in its room.

**NETWORK CONNECTION ERROR after the Raider's match.** Leaving a room makes the game close and reopen its matching
connection two or three times in a row. `sub_1405958A0` refuses to connect while the thread of the old connection still
runs (finished flag +0x49), and the lobby shows the dialog when the connection is not up at 0x16. The thread ends
65-213 ms after the disconnect; our `get_diarkis_matching_server_info` answer was there in about 50 ms. de8b834 holds that
answer for 500 ms. Live, leaving a room from the menu: the thread ended 90, 213 and 119 ms after the request, each time
before the connect, so the waiting HTTP call does not stop the thread from ending. At the end of a match (run
`20261207-071656` and the three E1 runs) the error is gone; over the E1 runs' 21 reconnects the thread ended after at most
121 ms and the earliest connect came at 557 ms.

**First lobby after a match.** The game opens the Manual (Practice Mode pages) over the Raider's role selection; Esc closes
it. Both clients then queued and the second match started (runs `20261207-074523`, `-080957`, `-083434`).

**Cancelling matchmaking.** Key 1 and OK send 12026 and set the matching module's step (+0x8C0) to 9. The cancel task
(`sub_140812700`) ends only when it has 13026 (+0x2D) and either a 12116 whose `cancelPrivateRoomId` is the player's own
room (+0x2C, `sub_140812570`) or 13026 status 10024 (+0x2E). With 13026 alone the game stayed on "Connecting...". The
entries of `cancelPrivateRoomMemberList` are `{"userId": "..."}` objects (reader `sub_14079F990`); a plain digit string is
parsed as a JSON number, and looking up "userId" in it is an access violation at 0x1403621CA. Live with both fixed: the
Raider goes back to the role selection, the Survivor to its room.

**Log trap.** Until f0962e1 a request that threw was logged as `-> 200`, although the client got 400 or 500. Older logs
cannot be used to show that an HTTP call succeeded.

### 2026-12-07 - C5/E8: a found match loses a player before the battle

Game Ver.1.9.1.002. "Live" = two real clients over Tailscale; one game is killed (no FIN) when the server forms the match.

**Before.** The other player stayed on "Establishing the connection..." for 180 s, then got "Failed to connect to room
members", 320001606. The same with the Raider or the Survivor gone. When the killed player came back and queued, no match
formed.

**What the game does (static).**

- 12123 (`{roomId}`, reader `sub_140786190`) and 22102 (`{connectionRoomId}`) share the handler `FUN_140819d80`. It compares
  no id. In every state except 0 and 13-15 the game goes to state 13, and states 13 -> 14 -> 15 -> 0 (`FUN_14081ab50`) drop
  the connection-room session and the match's data and wait for a new 12105.
- A new 12105 is accepted only in states 0, 14 and 15, otherwise error 1600 (`FUN_140819b90`). Ours follows 1.5 s after a
  match forms, so a match that forms right after the 12123 is not too early.
- 12116 about another player's room is ignored (`FUN_140803190`). It is no way to tell the rest of a match.
- The game's own limits: 30 s until the members are ready (1620), 60 s for P2P (1621), 180 s for the whole phase (1606). All
  three end in an error.

**Now.** The others get 12123 and keep their place in the queue. The leaver's party gets the 12116 for its own room and
leaves the queue. The players of a found match have 30 s from its forming to reach the connection room (live clients need
2.6 s); who is missing then is taken out like a leaver.

**Live with the fix.** Six runs. The 12123 goes out 30.0-30.5 s after the match formed, the screen goes back to the normal search with its
Cancel button, and the connection-room session ends within 0.1 s. When the killed player queued again, the waiting player got
the second match and the battle started, without any input.

**Not covered.** A clean leave (FIN or 12002) was not tried live after a match was found; it sends the same 12123, without
the wait. A player who drops after everyone joined and before battle/start is still left to the game's own 60 s limit. The
player count on the waiting player's screen stays at the lost match's number until the next 12102.

## Next update checklist

- [x] Record the build/test/format result on merged PR #5; build and tests pass,
      with five baseline import-order findings documented.
- [ ] Recover room-create response and matching-complete notification parsing.
- [ ] Confirm the remaining request serializer candidates and command metadata.
- [x] Resolve the join-field spelling disagreement with capture evidence.
- [x] Complete Milestone 1 golden transport tests.
- [x] Complete Milestone 2 CSMS and fragmentation tests.
- [x] Record the first isolated eight-client result without claiming success
      before the captured exit criteria pass.
- [x] Complete Milestone 4 synthetic connection-room and P2P tests.
- [x] Complete the synthetic HTTP lifecycle replay.
- [x] Confirm the queue-version and selectable-stage response shapes with capture
      evidence.
- [ ] Run native-client validation with an external firewall and packet capture.
