using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BreakerServer.Protocol.Diarkis;
using Microsoft.Extensions.Logging;

namespace BreakerServer.Services;

public sealed record OutgoingRoomCommand(
    string TargetUserId,
    ushort Command,
    byte Version,
    byte Status,
    byte[] Plaintext,
    bool Reliable = true);

/// <summary>
/// Players-mode connection rooms (22xxx on the session listener). The humans of one match group
/// (<see cref="MatchmakingCoordinator.FindConnectionGroup"/>) attach with 22000 (host) or 22001 to one room, keyed
/// by the group's connection room id. Each gets {status, diarkisRoomId = "&lt;battleRoomId&gt;-conn"}; when the
/// last human has attached, the host gets 22100 {roomMemberList}, and each non-host gets it once the host's SDP has
/// reached it as 22104 (see <see cref="Attach"/>). A member's 22004 SDP goes to every other member as 22104
/// {userId, sdpData}, unchanged. 22002 is the member's end-of-match report (it stays in the room);
/// 22005 lists every member who attached with isBattleFinished. Any other 22000-22099 id gets {status:0}. Requests other
/// than attach find the room by membership: the live client closes its matching session after battle/start, which
/// drops the player from matchmaking. A member leaves with RoomLeave (cmd 102), when its last session-listener
/// session closes (<see cref="RemoveMember"/>) or when it attaches to another room, so a user is in at most one room;
/// the last member out removes the room. Lock order: this coordinator's lock, then the matchmaking coordinator's,
/// never the reverse.
/// </summary>
public sealed class ConnectionRoomCoordinator(MatchmakingCoordinator matchmaking, ILogger<ConnectionRoomCoordinator>? logger = null)
{
    private sealed class Member(string userId, ushort platform)
    {
        public string UserId { get; } = userId;
        public ushort Platform { get; } = platform;
        public string? SdpData { get; set; }
        /// <summary>The "ip:port" the session listener put in this member's heartbeat reply: the client's own address
        /// as it knows it. Null until a heartbeat was seen.</summary>
        public string? ServerSeenAddress { get; set; }
        /// <summary>The client's local addresses, from its first heartbeat.</summary>
        public IReadOnlyList<string> LocalAddresses { get; set; } = [];
        public int P2PCompleted { get; set; }
        /// <summary>The member sent 22002 (end-of-match report). A member who left the room is no longer a Member;
        /// 22005 lists it as finished (see <see cref="Room.Attached"/>).</summary>
        public bool BattleFinished { get; set; }
    }

    private sealed class Room(string connectionRoomId, string battleRoomId, IReadOnlyList<string> humans)
    {
        public string ConnectionRoomId { get; } = connectionRoomId;
        public string BattleRoomId { get; } = battleRoomId;
        /// <summary>The match's humans when the room was created, in group order (the 22100 list).</summary>
        public IReadOnlyList<string> Humans { get; } = humans;
        /// <summary>The synthetic mesh room id (cmd 101 reply, Nov-08 code); not the id the client is told.</summary>
        public string DiarkisRoomId { get; } = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")[..20];
        /// <summary>The members in the room now, in attach order.</summary>
        public List<Member> Members { get; } = [];
        /// <summary>Every user who ever attached, in first-attach order (the 22005 list; one who left counts as finished).</summary>
        public List<string> Attached { get; } = [];
        /// <summary>Every human had attached (22100 went to the host, or to everyone in a room without a host).</summary>
        public bool AllJoined { get; set; }
        /// <summary>The member that attached with 22000 (the host); null when everyone attached with 22001.</summary>
        public string? HostUserId { get; set; }
        /// <summary>The host's latest 22004 sdpData; null until the host sent one. Kept when the host leaves.</summary>
        public string? HostSdp { get; set; }
        /// <summary>The 48 bytes of every 127 push in this room (AES key, IV, HMAC key for the players' direct
        /// packets): random, made on the first 127 and reused. The server never uses them itself.</summary>
        public byte[]? P2PKeys { get; set; }
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, Room> _rooms = new(StringComparer.Ordinal);

    public int RoomCount
    {
        get
        {
            lock (_sync)
                return _rooms.Count;
        }
    }

    /// <summary>Members summed over all rooms.</summary>
    public int MemberCount
    {
        get
        {
            lock (_sync)
                return _rooms.Values.Sum(room => room.Members.Count);
        }
    }

    /// <summary>True when this coordinator serves the user's 22xxx: the user is in a formed match group or
    /// already in a connection room.</summary>
    public bool Owns(string? userId)
    {
        if (userId is null)
            return false;
        lock (_sync)
            return matchmaking.FindConnectionGroup(userId) is not null || FindRoomOf(userId) is not null;
    }

    public IReadOnlyList<OutgoingCsms> Handle(CsmsPacket request)
    {
        // Practice (42xxx) is the same thing 20000 higher, so it's handled as 22xxx and shifted back after.
        var offset = request.SubId >= 40000 ? 20000u : 0;
        var casual = request with { SubId = request.SubId - offset };
        lock (_sync)
        {
            IReadOnlyList<OutgoingCsms> output = casual.SubId switch
            {
                // The 22000 sender is the host: non-hosts (22001) get 22100 only after the host's SDP.
                22000 => Attach(casual, 23000),
                22001 => Attach(casual, 23001),
                22004 => UpdateSdp(casual),
                22002 => ReportBattleFinish(casual),
                22005 => CheckBattleFinish(casual),
                // Every 22000-22099 request gets a reply (e.g. 22003 ReportAFK).
                >= 22000 and <= 22099 => Unhandled(casual),
                _ => throw new InvalidDataException($"Unsupported connection-room sub-ID {request.SubId}.")
            };
            return output.Select(x => x with { SubId = x.SubId + offset }).ToArray();
        }
    }

    /// <summary>Stores the member's addresses from its heartbeats (session listener): the "ip:port" the server put
    /// in its heartbeat reply and the client's local addresses. No-op for a user in no room; a null server-seen
    /// address keeps the stored one. Returns the 127 pushes to send again when this is the member's first address
    /// and the room already had a 127.</summary>
    public IReadOnlyList<OutgoingRoomCommand> SetEndpoints(string userId, string? serverSeenAddress, IReadOnlyList<string> localAddresses)
    {
        lock (_sync)
        {
            if (FindRoomOf(userId) is not { } room)
                return [];
            var member = room.Members.First(x => x.UserId == userId);
            var firstAddress = member.ServerSeenAddress is null && serverSeenAddress is not null;
            member.ServerSeenAddress = serverSeenAddress ?? member.ServerSeenAddress;
            member.LocalAddresses = localAddresses;
            // the others already got a 127 without this player, send it again so they connect to them too
            return firstAddress && room.P2PKeys is not null ? StartP2PSync(room, member) : [];
        }
    }

    /// <summary>The member's stored addresses (see <see cref="SetEndpoints"/>).</summary>
    public (string? ServerSeenAddress, IReadOnlyList<string> LocalAddresses) Endpoints(string userId)
    {
        lock (_sync)
        {
            var member = FindMember(userId);
            return (member.ServerSeenAddress, member.LocalAddresses);
        }
    }

    public int P2PCompleted(string userId)
    {
        lock (_sync)
            return FindMember(userId).P2PCompleted;
    }

    /// <summary>True when the user is in a connection room built by real-player matchmaking.</summary>
    public bool IsRoomMember(string? userId)
    {
        if (userId is null)
            return false;
        lock (_sync)
            return FindRoomOf(userId) is not null;
    }

    /// <summary>The user leaves its connection room (the session listener calls this when the user's last session
    /// there closes, FIN or idle timeout). Later 22005 of the others list it as finished; the room goes when it is
    /// empty. Nothing is sent, and matchmaking is not touched. No-op for a user in no room.</summary>
    public void RemoveMember(string userId)
    {
        lock (_sync)
        {
            if (FindRoomOf(userId) is { } room)
                Leave(room, room.Members.First(x => x.UserId == userId), "session closed");
        }
    }

    public IReadOnlyList<OutgoingRoomCommand> HandleRoomCommand(
        string userId,
        CommandEnvelope envelope)
    {
        lock (_sync)
        {
            var (room, member) = RequireRoomMember(userId);
            return envelope.Command switch
            {
                11 => MemberList(room),
                101 => [Reply(member, 101, 1, RoomGuidResponse(room))],
                // RoomLeave (live: version 1, sent twice at match end, "room id + user id" then "user id"; the body
                // is not parsed): the bots-mode answer (status 1, empty; unanswered, the client stayed on "now
                // loading", 2026-11-11) and the member leaves. Nothing goes to the others. The second 102 comes
                // from a non-member and gets the service's bots-mode answer.
                102 => RoomLeave(room, member),
                103 => Broadcast(room, member, envelope.Body),
                // RoomRegister: the bots-mode answer (version 1, status 1, empty), live-accepted.
                115 => [new OutgoingRoomCommand(member.UserId, 115, 1, 1, [])],
                127 => StartP2PSync(room, member),
                19 => RelayProfile(room, member, envelope.Body, command: 19),
                24 => RelayProfile(room, member, envelope.Body, command: 24),
                104 => RelayMessage(room, member, envelope.Body),
                301 => P2PComplete(member),
                _ => throw new InvalidDataException($"Unsupported session-room command {envelope.Command}.")
            };
        }
    }

    // 22000 / 22001: join the match's room (created on the first attach). Every member is told the same
    // diarkisRoomId. The 22000 sender is the host. 22100 goes to the host once the last human attached, and to a
    // non-host once the last human attached AND the host's SDP is known, right after that SDP as 22104 (E0, live
    // runs 20261130-095711 / -103307: a non-host given 22100 before the host's SDP left with 320001612). A non-host
    // that attaches after the host's 22004 gets the stored host SDP as 22104 with its reply. A member that attaches
    // again after all-joined gets the same again. In a room with no 22000 attacher, 22100 goes to every member on the
    // last attach (the old behaviour). No 22101 here.
    private IReadOnlyList<OutgoingCsms> Attach(CsmsPacket request, uint responseId)
    {
        Room room;
        if (matchmaking.FindConnectionGroup(request.UserId) is { } group)
        {
            if (!_rooms.TryGetValue(group.ConnectionRoomId, out room!))
            {
                room = new Room(group.ConnectionRoomId, group.BattleRoomId, group.HumanUserIds);
                _rooms.Add(room.ConnectionRoomId, room);
            }
        }
        else
        {
            // Matchmaking forgot the player (matching session closed after battle/start): keep its room.
            room = FindRoomOf(request.UserId)
                ?? throw new InvalidDataException("The user has no match group and no connection room.");
        }

        var requested = ConnectionRoomIdOf(request.Data);
        if (requested != room.BattleRoomId && requested != room.ConnectionRoomId)
            logger?.LogWarning("Connection room {ConnectionRoomId}: {SubId} from {User} names connectionRoomId {Requested}; using the match's room",
                room.ConnectionRoomId, request.SubId, Short(request.UserId), requested ?? "(none)");

        // A user is in at most one room: attaching to a new match's room (requeue) leaves the old one.
        if (FindRoomOf(request.UserId) is { } previous && previous != room)
            Leave(previous, previous.Members.First(x => x.UserId == request.UserId), "attached to another room");

        var member = room.Members.FirstOrDefault(x => x.UserId == request.UserId);
        if (member is null)
        {
            member = new Member(request.UserId, request.Platform);
            room.Members.Add(member);
            if (!room.Attached.Contains(request.UserId))
                room.Attached.Add(request.UserId);
        }
        matchmaking.SetConnected(request.UserId, room.ConnectionRoomId, true);
        if (responseId == 23000)
            room.HostUserId ??= request.UserId;

        var output = new List<OutgoingCsms>
        {
            Response(member, responseId, new { status = 0, diarkisRoomId = $"{room.BattleRoomId}-conn" })
        };
        if (room.HostSdp is not null && !IsHost(room, member))
            output.Add(HostSdpPush(room, member));
        // with 3+ players a late joiner also needs the other non-hosts sdp or those two never connect
        output.AddRange(room.Members
            .Where(other => other != member && !IsHost(room, other) && other.SdpData is not null)
            .Select(other => Push(member, 22104, new { userId = other.UserId, sdpData = other.SdpData })));
        if (room.AllJoined)
        {
            if (Released(room, member))
                output.Add(AllJoined(room, member));
        }
        else if (room.Humans.All(human => room.Members.Any(x => x.UserId == human)))
        {
            room.AllJoined = true;
            output.AddRange(room.Members.Where(target => Released(room, target)).Select(target => AllJoined(room, target)));
        }

        logger?.LogInformation("Connection room {ConnectionRoomId}: {User} attached ({Attached}/{Humans}){AllJoined}",
            room.ConnectionRoomId, Short(request.UserId), room.Members.Count, room.Humans.Count,
            !room.AllJoined ? string.Empty
            : room.HostUserId is not null && room.HostSdp is null ? ", all joined (non-hosts wait for the host's SDP)"
            : ", all joined");
        return output;
    }

    private static bool IsHost(Room room, Member member) => member.UserId == room.HostUserId;

    // After all-joined, 22100 may go to this member: the host, anyone in a room without a host, or a non-host once
    // the host's SDP is known.
    private static bool Released(Room room, Member target) =>
        room.HostUserId is null || IsHost(room, target) || room.HostSdp is not null;

    private static OutgoingCsms HostSdpPush(Room room, Member target) =>
        Push(target, 22104, new { userId = room.HostUserId, sdpData = room.HostSdp });

    // 22100 BattleRoomAllJoined: the match's humans, in group order, with no status key (live shape).
    private static OutgoingCsms AllJoined(Room room, Member target) =>
        Push(target, 22100, new { roomMemberList = room.Humans.Select(userId => new { userId }).ToArray() });

    // 22004 {connectionRoomId, sdpData}: store the member's SDP as the exact string (the live one has duplicate
    // pf_uid keys; never parse or re-serialize it), reply 23004 {status:0}, then push 22104 {userId, sdpData} to
    // every other member in room order (shape from the Nov-08 synthetic coordinator). pf_uid / p2p_uid are the
    // client's own, forwarded unchanged. A body without sdpData gets the reply and no push. The host's SDP is kept
    // for later joiners, and its first one after all-joined adds 22100 after each non-host's 22104 (see Attach).
    private IReadOnlyList<OutgoingCsms> UpdateSdp(CsmsPacket request)
    {
        var room = FindRoomOf(request.UserId);
        if (room is null)
        {
            logger?.LogWarning("Connection room: 22004 from {User}, who is in no room; answering status 0", Short(request.UserId));
            return [Plain(request, 23004, new { status = 0 })];
        }

        var member = room.Members.First(x => x.UserId == request.UserId);
        var output = new List<OutgoingCsms> { Response(member, 23004, new { status = 0 }) };
        using var data = JsonDocument.Parse(request.Data);
        if (data.RootElement.ValueKind != JsonValueKind.Object || !data.RootElement.TryGetProperty("sdpData", out _))
        {
            logger?.LogWarning("Connection room {ConnectionRoomId}: 22004 from {User} has no sdpData; nothing forwarded",
                room.ConnectionRoomId, Short(request.UserId));
            return output;
        }

        member.SdpData = StringProperty(data.RootElement, "sdpData");
        // The host's first SDP after all-joined releases the non-hosts: each gets its 22104 and then its 22100.
        // A non-host's SDP releases nothing.
        var releases = IsHost(room, member) && room.HostSdp is null && room.AllJoined;
        if (IsHost(room, member))
            room.HostSdp = member.SdpData;
        foreach (var target in room.Members.Where(x => x.UserId != member.UserId))
        {
            output.Add(Push(target, 22104, new { userId = member.UserId, sdpData = member.SdpData }));
            if (releases)
                output.Add(AllJoined(room, target));
        }
        logger?.LogInformation("Connection room {ConnectionRoomId}: SDP from {User} forwarded to {Count} member(s){Released}",
            room.ConnectionRoomId, Short(request.UserId), room.Members.Count - 1,
            releases ? ", all joined released to the non-hosts" : string.Empty);
        return output;
    }

    // 22002 ProtocolRequestCasualReportBattleFinish (sub_14077F710: roomId + a list of {userId, holePunchingState,
    // rttAtConnectionCheck, rttAtBattleEnd}, "usertList" in the SDK header). The list's JSON key is unproven, so the
    // body is logged (Debug: it holds tokens) and never parsed. The member is marked finished and stays in the room;
    // no 22105. Its order against battle/result is unknown; neither depends on the other.
    private IReadOnlyList<OutgoingCsms> ReportBattleFinish(CsmsPacket request)
    {
        var room = FindRoomOf(request.UserId);
        if (room is null)
        {
            logger?.LogWarning("Connection room: 22002 from {User}, who is in no room; answering status 0", Short(request.UserId));
            return [Plain(request, 23002, new { status = 0 })];
        }

        var member = room.Members.First(x => x.UserId == request.UserId);
        member.BattleFinished = true;
        logger?.LogInformation("Connection room {ConnectionRoomId}: {User} reported battle finish ({Finished}/{Members})",
            room.ConnectionRoomId, Short(request.UserId), room.Members.Count(x => x.BattleFinished), room.Members.Count);
        logger?.LogDebug("Connection room {ConnectionRoomId}: 22002 body {Data}", room.ConnectionRoomId, request.Data);
        return [Response(member, 23002, new { status = 0 })];
    }

    // 22005 CheckBattleFinish: the body is ignored. 23005 {status:0, userList:[{userId, isBattleFinished}]}, one entry
    // per user who attached, in first-attach order (shape from the bots-mode answer the client accepted live). A user
    // who left the room is finished.
    private IReadOnlyList<OutgoingCsms> CheckBattleFinish(CsmsPacket request)
    {
        var room = FindRoomOf(request.UserId);
        if (room is null)
        {
            logger?.LogWarning("Connection room: 22005 from {User}, who is in no room; answering an empty list", Short(request.UserId));
            return [Plain(request, 23005, new { status = 0, userList = Array.Empty<object>() })];
        }

        var member = room.Members.First(x => x.UserId == request.UserId);
        return [Response(member, 23005, new
        {
            status = 0,
            userList = room.Attached.Select(userId => new
            {
                userId,
                isBattleFinished = room.Members.FirstOrDefault(x => x.UserId == userId)?.BattleFinished ?? true
            }).ToArray()
        })];
    }

    private IReadOnlyList<OutgoingCsms> Unhandled(CsmsPacket request)
    {
        logger?.LogWarning("Connection room: unhandled request {Id} from {User}; answering status 0",
            request.SubId, Short(request.UserId));
        return [Plain(request, request.SubId + 1000, new { status = 0 })];
    }

    private Room? FindRoomOf(string userId) =>
        _rooms.Values.FirstOrDefault(room => room.Members.Any(member => member.UserId == userId));

    private static string? ConnectionRoomIdOf(string json)
    {
        try
        {
            using var data = JsonDocument.Parse(json);
            return data.RootElement.ValueKind == JsonValueKind.Object &&
                   data.RootElement.TryGetProperty("connectionRoomId", out var value) &&
                   value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The login token is a credential: logs keep its first 8 characters.
    private static string Short(string userId) => userId.Length <= 8 ? userId : userId[..8];

    private IReadOnlyList<OutgoingRoomCommand> MemberList(Room room)
    {
        var payload = room.Members.SelectMany(x => UidRecord(x.UserId)).ToList();
        if (room.Members.Count > 1)
            payload.AddRange(UidRecord(room.Members[0].UserId));
        return room.Members.Select(x => Reply(x, 11, 1, payload.ToArray())).ToArray();
    }

    private IReadOnlyList<OutgoingRoomCommand> RoomLeave(Room room, Member member)
    {
        Leave(room, member, "RoomLeave");
        return [new OutgoingRoomCommand(member.UserId, 102, 1, 1, [])];
    }

    // The member leaves the room (RoomLeave, its last session closed, or it attached to another room). It stays in
    // room.Attached, so the others' 22005 list it as finished. No notice to the others (ruling: no live evidence of
    // one, and they are leaving too). The last member out removes the room.
    private void Leave(Room room, Member member, string reason)
    {
        room.Members.Remove(member);
        // Before everyone joined, the match's connect deadline counts it as missing again.
        if (!room.AllJoined)
            matchmaking.SetConnected(member.UserId, room.ConnectionRoomId, false);
        if (room.Members.Count == 0)
            _rooms.Remove(room.ConnectionRoomId);
        logger?.LogInformation("Connection room {ConnectionRoomId}: {User} left ({Reason}), {Members} remain{Removed}",
            room.ConnectionRoomId, Short(member.UserId), reason, room.Members.Count,
            room.Members.Count == 0 ? ", room removed" : string.Empty);
    }

    // 103 RoomBroadcast (client sub_140D892E0; name table FUN_140da1470): [reliable: 1 byte][room id ASCII, no length
    // prefix][message]. No response (the client's response table has no 103). Every OTHER member gets the 103 push
    // (sub_140D8A250): a bytes list with one item = the message, version 1, status 0xFF, the sender's reliable flag.
    // Whether the official server also echoed the broadcast to its sender is unknown (decomp notes), so it gets none.
    private IReadOnlyList<OutgoingRoomCommand> Broadcast(Room room, Member member, byte[] plaintext)
    {
        var (reliable, offset) = ReadRoomPrefix(room, plaintext, "Room broadcast");
        var message = plaintext.AsSpan(offset).ToArray();
        var payload = DiarkisPacketFactory.Combine(U32(message.Length), message);
        return room.Members.Where(x => x != member)
            .Select(x => new OutgoingRoomCommand(x.UserId, 103, RoomPushVersion, 0xFF, payload, reliable)).ToArray();
    }

    // The front of a room command body sent with a room id (103, 104): byte 0 = reliable, then the room id as ASCII
    // with no length prefix: the live "<battleRoomId>-conn" (the 23000 diarkisRoomId) or the legacy 52-character
    // DiarkisRoomId. Returns the reliable flag and the offset after the room id.
    private static (bool Reliable, int Offset) ReadRoomPrefix(Room room, byte[] plaintext, string what)
    {
        if (plaintext.Length < 1)
            throw new InvalidDataException($"Invalid {what.ToLowerInvariant()}.");
        var roomId = new[] { $"{room.BattleRoomId}-conn", room.DiarkisRoomId }
            .Select(Encoding.ASCII.GetBytes)
            .FirstOrDefault(id => plaintext.AsSpan(1).StartsWith(id))
            ?? throw new InvalidDataException($"{what} names an unknown room id.");
        return (plaintext[0] != 0, 1 + roomId.Length);
    }

    private IReadOnlyList<OutgoingRoomCommand> RelayProfile(Room room, Member member, byte[] plaintext, ushort command)
    {
        if (command == 19)
        {
            if (plaintext.Length != 26 || plaintext[0] != 0 || plaintext[1] != 0x12)
                throw new InvalidDataException("Invalid profile relay.");
            var uid = Encoding.ASCII.GetString(plaintext, 2, 18);
            if (uid != member.UserId)
                throw new InvalidDataException("Profile sender does not match the session user.");
            var payload = DiarkisPacketFactory.Combine([0x12], plaintext.AsSpan(2).ToArray());
            return room.Members.Where(x => x.UserId != member.UserId)
                .Select(x => new OutgoingRoomCommand(x.UserId, 19, 0, 0xFF, payload, Reliable: false)).ToArray();
        }

        if (plaintext.Length < 104 || plaintext[0] != 0)
            throw new InvalidDataException("Invalid addressed profile relay.");
        var targetUid = Encoding.ASCII.GetString(plaintext, 61, 18);
        var senderUid = Encoding.ASCII.GetString(plaintext, 80, 18);
        var target = RequireMember(room, targetUid);
        if (senderUid != member.UserId)
            throw new InvalidDataException("Addressed profile sender does not match the session user.");
        return [new OutgoingRoomCommand(target.UserId, 24, 0, 0xFF,
            DiarkisPacketFactory.Combine([0x12], plaintext.AsSpan(80, 24).ToArray()), Reliable: false)];
    }

    // Session-room cmd 104 (room message): byte 0 = reliable; the room id as ASCII with no length prefix (live:
    // "<battleRoomId>-conn", the 23000 diarkisRoomId, run 20261130-104027; the synthetic tests use the 52-character
    // DiarkisRoomId); a 4-byte BE recipient-block length; the recipients, each a 4-byte BE length + user id; then the
    // message. Each named recipient gets 104 {U32(len) + message} with the sender's reliable flag.
    // Room pushes (103 broadcast, 104 message, 127 P2P sync) must carry version 1: the client's room push dispatcher
    // (FUN_140d8d800) switches on the command only for version 1, and those handlers have no other caller, so a
    // version-0 push is ACKed by the transport and then dropped (rea in breakers-re, 2026-11-30).
    private const byte RoomPushVersion = 1;

    private IReadOnlyList<OutgoingRoomCommand> RelayMessage(Room room, Member member, byte[] plaintext)
    {
        var (reliable, offset) = ReadRoomPrefix(room, plaintext, "Room message");
        if (plaintext.Length < offset + 4)
            throw new InvalidDataException("Invalid room message.");
        var blockLength = BinaryPrimitives.ReadUInt32BigEndian(plaintext.AsSpan(offset, 4));
        offset += 4;
        if (blockLength > int.MaxValue || offset + (long)blockLength > plaintext.Length)
            throw new InvalidDataException("Invalid room-message recipient block.");

        var recipients = new List<Member>();
        var blockEnd = offset + (int)blockLength;
        while (offset < blockEnd)
        {
            if (offset + 4 > blockEnd)
                throw new InvalidDataException("Invalid room-message recipient length.");
            var length = BinaryPrimitives.ReadUInt32BigEndian(plaintext.AsSpan(offset, 4));
            offset += 4;
            if (length > int.MaxValue || (long)offset + length > blockEnd)
                throw new InvalidDataException("Invalid room-message recipient length.");
            recipients.Add(RequireMember(room, Encoding.ASCII.GetString(plaintext, offset, (int)length)));
            offset += (int)length;
        }

        var message = plaintext.AsSpan(blockEnd).ToArray();
        if (message.Length < 16)
            throw new InvalidDataException("Room message has no sender ID.");
        var payload = DiarkisPacketFactory.Combine(U32(message.Length), message);
        return recipients.Select(x => new OutgoingRoomCommand(
            x.UserId, 104, RoomPushVersion, 0xFF, payload, reliable)).ToArray();
    }

    private static IReadOnlyList<OutgoingRoomCommand> P2PComplete(Member member)
    {
        member.P2PCompleted++;
        return [];
    }

    // 127 RoomStartP2PSync (client sub_140D998D0; body = 1 byte linkedClients, always 0 in this game). No response:
    // ANY response makes the client raise its P2P-sync event as "no success, no peers" (sub_140D947F0). Instead every
    // member, the sender included, gets the 127 push (sub_140D93F40), each time any member sends 127. Payload = a
    // bytes list with ONE item: 16-byte AES key, 16-byte IV, 16-byte HMAC key (random, one set per room: everyone must
    // get the same 48 bytes), then a text list of pairs per member: its user id (the 32-character login token, the
    // client's own user id and its sdpData p2p_uid), then Base64 of a text list whose first entry is the member's
    // server-seen "ip:port" (the text of its heartbeat reply, by which each client skips itself) and then its local
    // addresses. A member with no server-seen address yet is left out (warning). Breakers decomp
    // scripts/network/diarkis_room_commands.md, "The 0x7F push".
    private IReadOnlyList<OutgoingRoomCommand> StartP2PSync(Room room, Member sender)
    {
        room.P2PKeys ??= RandomNumberGenerator.GetBytes(48);
        var listed = room.Members.Where(x => x.ServerSeenAddress is not null).ToArray();
        if (listed.Length < room.Members.Count)
            logger?.LogWarning("Connection room {ConnectionRoomId}: 127 push leaves out {Users} (no heartbeat address yet)",
                room.ConnectionRoomId, string.Join(", ", room.Members.Where(x => x.ServerSeenAddress is null).Select(x => Short(x.UserId))));

        var pairs = listed.SelectMany(x =>
        {
            // Only the server-seen address. Live (run 20261130-140543) the host also tried the peer's local NAT
            // address 192.168.42.3 from this list; the DLL blocked the send (outside allowed_networks) and the session
            // failed. Local addresses are not reachable between VMs (or players) anyway.
            var addresses = TextList([x.ServerSeenAddress!]);
            return TextList([x.UserId, Convert.ToBase64String(addresses)]);
        }).ToArray();
        var item = DiarkisPacketFactory.Combine(room.P2PKeys, pairs);
        var payload = DiarkisPacketFactory.Combine(U32(item.Length), item);
        logger?.LogInformation("Connection room {ConnectionRoomId}: 127 from {User}: P2P sync push ({Listed} address list(s)) to {Members} member(s)",
            room.ConnectionRoomId, Short(sender.UserId), listed.Length, room.Members.Count);
        return room.Members.Select(x => new OutgoingRoomCommand(x.UserId, 127, RoomPushVersion, 0xFF, payload)).ToArray();
    }

    // A Diarkis text list: each item a 4-byte BE length + ASCII, one after another.
    private static byte[] TextList(IEnumerable<string> items) =>
        items.SelectMany(text =>
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            return DiarkisPacketFactory.Combine(U32(bytes.Length), bytes);
        }).ToArray();

    private static byte[] RoomGuidResponse(Room room) =>
        DiarkisPacketFactory.Combine(new byte[4], Uid(room.DiarkisRoomId));

    private static byte[] UidRecord(string userId) => DiarkisPacketFactory.Combine(U32(18), Uid(userId));
    private static byte[] Uid(string value) => Encoding.ASCII.GetBytes(value);
    private static byte[] U32(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)value);
        return bytes;
    }

    private static OutgoingCsms Response(Member member, uint subId, object data) =>
        new(member.UserId, member.Platform, subId, JsonSerializer.Serialize(data), Push: false);

    // A reply addressed from the request itself (sender in no room, or an id the room does not handle).
    private static OutgoingCsms Plain(CsmsPacket request, uint subId, object data) =>
        new(request.UserId, request.Platform, subId, JsonSerializer.Serialize(data), Push: false);

    private static OutgoingCsms Push(Member member, uint subId, object data) =>
        new(member.UserId, member.Platform, subId, JsonSerializer.Serialize(data), Push: true);

    private static OutgoingRoomCommand Reply(Member member, ushort command, byte status, byte[] payload) =>
        new(member.UserId, command, 0, status, payload);

    private (Room Room, Member Member) RequireRoomMember(string userId)
    {
        var room = FindRoomOf(userId) ?? throw new InvalidDataException("Missing room ID");
        return (room, room.Members.First(x => x.UserId == userId));
    }

    private static Member RequireMember(Room room, string userId) =>
        room.Members.FirstOrDefault(x => x.UserId == userId)
        ?? throw new InvalidDataException("The target user is not a room member.");

    private Member FindMember(string userId) => RequireRoomMember(userId).Member;

    private static string StringProperty(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.GetRawText()
            : string.Empty;
}
