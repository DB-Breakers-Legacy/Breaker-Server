using MessagePack;
using BreakerServer.Configuration;
using BreakerServer.Infrastructure;
using BreakerServer.Protocol.Diarkis;
using BreakerServer.Protocol.Game;
using System.Text.Json;
using System.Text.Json.Nodes;
using BreakerServer.Services;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BreakerServer.Network;

/// <summary>
/// Diarkis RUDP peer (server side). Port of the Python reference peer (Breaker-Server src/diarkis_peer.py),
/// whose behaviour comes from decrypted captures of the official servers.
///
/// Two listeners run: the matching listener (UdpPort, handed out by battle/get_diarkis_matching_server_info)
/// and the session listener (UdpSessionPort, handed out by battle/get_connection_server_info). The session
/// listener is the Python "probe" listener: it does not push server addresses after bootstrap and answers
/// a command 0x55F0 that is not a game message with a 0x0002 redirect.
///
/// Keys: every session's key set is issued over HTTP and stored in <see cref="SessionKeyRegistry"/>; the
/// client names its session by the 16-byte SID in clear text, and this service looks the keys up by it.
///
/// Casual matchmaking (12000 / 22000) has two modes, chosen by Breaker:CasualMatchmaking:
///   "bots" (default): the room is filled with bot members after a short search (practice-room flow below).
///   "players": real players are grouped by <see cref="MatchmakingCoordinator"/> (12xxx, matching listener) and
///   attach to one connection room per match through <see cref="ConnectionRoomCoordinator"/> (22xxx, session
///   listener, which also relays room commands). Both use the live GameMessage frame, as bots mode does; every
///   frame to a player reuses that player's latest request header. Players-mode 22xxx is never redirected.
/// Practice (32000 / 42000) uses the practice-room flow in "bots" mode and the coordinators in "players" mode.
/// </summary>
public sealed class DiarkisUdpService(
    IOptions<BreakerOptions> options,
    ILogger<DiarkisUdpService> logger,
    bool sessionListener = false,
    SessionKeyRegistry? sessionKeys = null,
    TimeSpan? retransmitInterval = null,
    MatchmakingCoordinator? coordinator = null,
    ConnectionRoomCoordinator? connectionRooms = null,
    PlayerPresence? presence = null) : BackgroundService
{
    private const int SidLength = 16;
    private const int MaxSeenSequences = 4096;
    private const int MaxFragmentChunkBytes = 1200;
    private const ushort CmdQueueKeepalive = 0x00DB;             // pushed every 5 s while queued for a real-player match
    private static readonly TimeSpan QueueKeepaliveInterval = TimeSpan.FromSeconds(5);
    private readonly TimeSpan _retransmitInterval = retransmitInterval ?? TimeSpan.FromMilliseconds(500);
    private readonly bool _realPlayers = options.Value.RealPlayerMatchmaking;
    // The client goes quiet on the matching session during a match; a 7-minute Trial Match outlasted the old
    // 2-minute timeout, the session was dropped and the client could not leave the room afterwards
    // (stuck on "now loading", 2026-11-11).
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);
    private static readonly byte[] DirectoryCommand = [0x0C, 0x0C, 0, 0, 0, 1];
    private static readonly byte[] RedirectMarker = [0xBE, 0xEF, 0xFE, 0xED];

    // Command names from the client's own name table (sub_140DA1470 in the game exe).
    private const ushort CmdInitOrHeartbeat = 0x0001;           // 1   "TcpHeartbeat / UdpEcho"
    private const ushort CmdRedirect = 0x0002;                  // 2   "Reconnect"
    private const ushort CmdUdpRequestHolePunch = 0x012F;       // 303 server -> client: punch toward this address
    private const ushort CmdUdpNotifyHolePunchDone = 0x0130;    // 304 client -> server: punch done
    private const ushort CmdUdpCheckNatType = 0x0131;           // 305 client -> server (16 zero bytes)
    private const ushort CmdConnectionRoomProbe = 0x55F0;
    private const ushort CmdPracticeRoom = 32000;                // 0x7D00, game messages 32xxx -> 33xxx
    private const ushort CmdCasualRoom = 12000;                  // 0x2EE0, casual (normal matchmaking) 12xxx -> 13xxx
    private const ushort CmdCasualConnection = 22000;            // 0x55F0, casual connection room 22xxx -> 23xxx
    // Normal matchmaking autofill: when no real player has joined this long after the role request, the room
    // is filled with bot members and the match starts (the client DLL adds the bots in the match).
    // 2026-11-12, project lead: bots join at the start of matchmaking for now ("until i tell you otherwise"), so
    // the default is 1 s (just after the search screen shows). BREAKER_AUTOFILL_SECONDS overrides it (30 = the
    // earlier behaviour: search for real players for 30 s first).
    private static readonly TimeSpan CasualAutofillAfter = TimeSpan.FromSeconds(
        double.TryParse(Environment.GetEnvironmentVariable("BREAKER_AUTOFILL_SECONDS"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var autofillSeconds) && autofillSeconds >= 0 ? autofillSeconds : 1);
    private const ushort CmdRoomLeave = 102;                     // 0x0066, Diarkis built-in room command (ver 1)
    private const ushort CmdRoomRegister = 115;                 // 0x0073, Diarkis built-in room command (ver 1)
    private const ushort CmdMemberStatus = 60000;
    private const ushort CmdPracticeConnection = 42000;         // 0xA410, connection room 42xxx -> 43xxx (session listener)
    // Captures show exactly two hole-punch requests per matching session (UdpPort, then UdpSessionPort).
    // Answering every "done" with a new request loops forever (seen live on 2026-11-10).
    private const int HolePunchRequestsPerSession = 2;

    private sealed class Session(string sid, DiarkisKeySet keys, IPEndPoint remote)
    {
        public string Sid { get; } = sid;
        // The login token these keys were issued to (null = unbound), captured when the session opens: the key registry
        // forgets keys after 15 minutes, a session can last longer.
        public string? BoundUser { get; init; }
        public DiarkisKeySet Keys { get; } = keys;
        public IPEndPoint Remote { get; set; } = remote;
        public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.UtcNow;
        public HashSet<int> SeenClientSequences { get; } = [];
        public int NextSequence;
        public SortedDictionary<int, byte[]> Unacked { get; } = [];  // our DAT seq -> command envelope
        public FragmentReassembler Fragments { get; } = new();
        public bool Bootstrapped;
        public int HolePunchRequests;
        public Dictionary<int, int> ResendCounts { get; } = [];
        public string? PracticeRoomId;
        public JsonObject? PracticeCreate;   // the player's 32000 request body (name, ranks, sdpData, ...)
        public JsonObject? PracticeDesire;   // the player's 32012 request body (desiredRole, desiredStageId)
        public string? PracticeSdp;          // latest sdpData from 32005 (member data set)
        public bool PracticeTrial;           // room set to Trial Match (32026 rivalBot 0): fill it with bot members
        public ushort RoomBase = CmdPracticeRoom;  // message family of the current room: 32000 practice, 12000 casual
        public bool CasualAutofillStarted;   // the 30 s autofill timer is running / has run for this room
        public string? ServerSeenAddress;   // "ip:port" this server put in its latest heartbeat reply (the client's own address)
        public IReadOnlyList<string> ClientLocalAddresses = [];   // the client's local addresses, from its first heartbeat
        // Real-player matchmaking ("players" mode): identity from the CSMS frames, outgoing fragment counter.
        public string? UserId;
        public ushort Platform;
        public GameMessage? LastCasualRequest;   // the latest 12xxx request: every frame to this session reuses its header
        public byte LastCasualVersion = 1;   // command version of that request, reused for pushes
        public GameMessage? LastConnectionRequest;   // the latest 22xxx request (session listener): its header frames every 22xxx to this session
        public byte LastConnectionVersion = 1;   // command version of that request
        public ushort FragmentSequence;
        public DateTimeOffset NextQueueKeepalive = DateTimeOffset.UtcNow;
    }

    private readonly BreakerOptions _options = options.Value;
    private readonly int _port = sessionListener ? options.Value.UdpSessionPort : options.Value.UdpPort;
    private readonly string _name = sessionListener ? "session" : "matching";
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly PlayerPresence _presence = presence ?? new();
    private UdpClient? _udp;

    private string PresenceKey(Session session) => $"{_name}:{session.Sid}";

    private string MatchingAddress => $"{_options.UdpHost}:{_options.UdpPort}";
    private string SessionAddress => $"{_options.UdpHost}:{_options.UdpSessionPort}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (sessionKeys is null)
        {
            logger.LogCritical("Diarkis {Listener} UDP service has no session key registry", _name);
            return;
        }

        using var udp = new UdpClient(new IPEndPoint(_options.BindIPAddress, _port));
        IgnoreConnectionResets(udp);
        _udp = udp;
        logger.LogInformation("Diarkis {Listener} UDP service listening on {Address}:{Port}", _name, _options.BindIPAddress, _port);

        var retransmit = RetransmitLoopAsync(udp, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await udp.ReceiveAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "UDP receive failed");
                continue;
            }

            try
            {
                await HandleAsync(udp, received.Buffer, received.RemoteEndPoint, stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to process UDP packet from {Remote}", received.RemoteEndPoint);
            }
        }

        try { await retransmit; } catch (OperationCanceledException) { }
    }

    private async Task HandleAsync(UdpClient udp, byte[] data, IPEndPoint remote, CancellationToken ct)
    {
        // Clear-text 0x0C0C directory query: no RUDP header, no crypto.
        if (data.Length >= 10 && data.AsSpan(2, 6).SequenceEqual(DirectoryCommand))
        {
            await HandleDirectoryAsync(udp, data, remote, ct);
            return;
        }

        if (data.Length < DatagramHeader.Length)
        {
            LogUnclassified(remote, data, "short");
            return;
        }

        var (sequence, type, payload) = DatagramHeader.Parse(data);
        switch ((DiarkisDatagramType)type)
        {
            case DiarkisDatagramType.Syn:
                await HandleSynAsync(udp, payload, remote, ct);
                return;
            case DiarkisDatagramType.Fin:
                await HandleFinAsync(udp, payload, remote, ct);
                return;
            case DiarkisDatagramType.Ack:
            case DiarkisDatagramType.Eack:
                HandleAck(sequence, payload);
                return;
            case DiarkisDatagramType.Unreliable:
            case DiarkisDatagramType.Reliable:
            case DiarkisDatagramType.Retransmit:  // a client DAT we did not acknowledge in time
                await HandleDatAsync(udp, sequence, (DiarkisDatagramType)type, payload, remote, ct);
                return;
            default:
                LogUnclassified(remote, data, $"unknown packet type {type}");
                return;
        }
    }

    // --- connection lifecycle ---

    private async Task HandleSynAsync(UdpClient udp, byte[] payload, IPEndPoint remote, CancellationToken ct)
    {
        if (payload.Length < SidLength)
        {
            LogUnclassified(remote, payload, "SYN shorter than a SID");
            return;
        }

        var sid = Convert.ToHexString(payload, 0, SidLength).ToLowerInvariant();
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sid, out var session))
            {
                if (!sessionKeys!.TryResolve(payload.AsSpan(0, SidLength), out var keys) || keys is null)
                {
                    logger.LogWarning("Diarkis {Listener} SYN with unknown or expired SID {Sid} from {Remote}: dropped",
                        _name, sid, remote);
                    return;
                }

                var opened = new Session(sid, keys, remote) { BoundUser = sessionKeys.BoundUser(sid) };
                _sessions[sid] = opened;
                if (opened.BoundUser is { } bound)
                    _presence.Open(PresenceKey(opened), bound);
                logger.LogInformation("Diarkis {Listener} session open sid={Sid} from={Remote} bound={Bound}", _name, sid, remote,
                    opened.BoundUser is null ? "no" : SensitiveLog.Id(opened.BoundUser));
            }
            else
            {
                session.Remote = remote;
                session.LastSeen = DateTimeOffset.UtcNow;
                TouchPlayer(session);
            }
        }

        await SendAsync(udp, DiarkisPacketFactory.Ack(0), remote, ct);  // bare ACK, sequence 0
    }

    // A live session keeps its queued player from expiring (called under _gate; the coordinator lock is the inner one).
    private void TouchPlayer(Session session)
    {
        if (!sessionListener && coordinator is not null && session.UserId is { } userId)
            coordinator.Touch(userId, session.LastSeen);
    }

    // A game restart gives a new sid with the same user id: the old session closing must not drop the player's
    // current queue entry or match. Call under _gate, after the session left _sessions.
    private IReadOnlyList<OutgoingCsms> RemoveUserIfLastSession(Session session)
    {
        if (coordinator is null || session.UserId is null
            || _sessions.Values.Any(s => s.UserId == session.UserId))
            return [];
        return coordinator.RemoveSession(session.UserId);
    }

    // Session listener: the user's last session here closed (FIN or idle timeout), so it leaves its connection room.
    // Same rule as RemoveUserIfLastSession; matchmaking is never touched (a match or battle is not ended here).
    // Call under _gate, after the session left _sessions.
    private void LeaveConnectionRoomIfLastSession(Session session)
    {
        if (connectionRooms is null || session.UserId is null
            || _sessions.Values.Any(s => s.UserId == session.UserId))
            return;
        connectionRooms.RemoveMember(session.UserId);
    }

    private async Task HandleFinAsync(UdpClient udp, byte[] payload, IPEndPoint remote, CancellationToken ct)
    {
        if (payload.Length < SidLength)
            return;

        var sid = Convert.ToHexString(payload, 0, SidLength).ToLowerInvariant();
        Session? session;
        IReadOnlyList<OutgoingCsms> notices;
        lock (_gate)
        {
            if (!_sessions.Remove(sid, out session))
                return;
            _presence.Close(PresenceKey(session));
            notices = RemoveUserIfLastSession(session);
            LeaveConnectionRoomIfLastSession(session);
        }

        // Bare ACK carrying our next DAT sequence (captures: teardown).
        await SendAsync(udp, DiarkisPacketFactory.Ack(session.NextSequence), remote, ct);
        await SendCasualAsync(udp, notices, ct);   // 12116 to the rest of a match the leaver was in
        logger.LogInformation("Diarkis {Listener} session closed sid={Sid}", _name, sid);
    }

    private void HandleAck(int sequence, byte[] payload)
    {
        // Header sequence = first acknowledged server DAT; payload = SID, then 20-byte records
        // [3-byte LE sequence][type][SID] for any further acknowledged sequences.
        if (payload.Length < SidLength)
            return;

        var sid = Convert.ToHexString(payload, 0, SidLength).ToLowerInvariant();
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sid, out var session))
                return;

            session.LastSeen = DateTimeOffset.UtcNow;
            TouchPlayer(session);
            if (session.Unacked.Remove(sequence, out var acked))
                LogAcked(session, sequence, acked);
            var sidBytes = payload.AsSpan(0, SidLength);
            for (var offset = SidLength; payload.Length - offset >= 20; offset += 20)
            {
                if (!payload.AsSpan(offset + 4, SidLength).SequenceEqual(sidBytes))
                    break;
                var extra = payload[offset] | (payload[offset + 1] << 8) | (payload[offset + 2] << 16);
                if (session.Unacked.Remove(extra, out var extraAcked))
                    LogAcked(session, extra, extraAcked);
            }
        }
    }

    private async Task HandleDatAsync(
        UdpClient udp,
        int sequence,
        DiarkisDatagramType type,
        byte[] payload,
        IPEndPoint remote,
        CancellationToken ct)
    {
        var headerLength = CommandEnvelopeCodec.ClientHeaderLength;
        if (payload.Length < headerLength + SidLength || !payload.AsSpan(0, 4).SequenceEqual(CommandEnvelopeCodec.Magic))
        {
            LogUnclassified(remote, payload, $"{type} without a command envelope");
            return;
        }

        var sid = Convert.ToHexString(payload, headerLength, SidLength).ToLowerInvariant();
        Session? session;
        bool duplicate;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sid, out session))
            {
                logger.LogWarning("Diarkis {Listener} {Type} for unknown session sid={Sid} from {Remote}", _name, type, sid, remote);
                return;
            }

            session.Remote = remote;
            session.LastSeen = DateTimeOffset.UtcNow;
            TouchPlayer(session);
            if (session.SeenClientSequences.Count >= MaxSeenSequences)
                session.SeenClientSequences.Clear();
            duplicate = !session.SeenClientSequences.Add(sequence);
        }

        // Every client DAT gets a bare ACK echoing its sequence; a repeat is only re-acknowledged.
        await SendAsync(udp, DiarkisPacketFactory.Ack(sequence), remote, ct);
        if (duplicate)
            return;

        // Fragmented message: envelope header, SID, then FF FE FD FC fragment header and a chunk of the blob.
        if (payload.Length >= headerLength + SidLength + 4 &&
            payload.AsSpan(headerLength + SidLength, 4).SequenceEqual(Fragmentation.Magic))
        {
            var unwrapped = Fragmentation.UnwrapClientFragment(payload, payload.AsSpan(headerLength, SidLength));
            if (unwrapped is null)
                return;

            var (fragmentCommand, fragment) = unwrapped.Value;
            byte[]? blob;
            lock (_gate)
                blob = session.Fragments.Add(fragment);
            if (blob is null)
                return;

            // The reassembled bytes are either the secure blob (Python reference) or whole command envelopes
            // (the matchmaking restoration's captures). An envelope starts with FE BE DE EF; as a blob length
            // that would be ~4 GB, so the two cannot be confused.
            if (!blob.AsSpan().StartsWith(CommandEnvelopeCodec.Magic))
            {
                await HandleSecureCommandAsync(udp, session, fragmentCommand, payload[4], blob, remote, ct);
                return;
            }

            payload = blob;
        }

        foreach (var envelope in CommandEnvelopeCodec.ParseAll(payload, fromClient: true))
        {
            if (envelope.Body.Length < SidLength)
                continue;
            await HandleSecureCommandAsync(udp, session, envelope.Command, envelope.Version, envelope.Body[SidLength..], remote, ct);
        }
    }

    private async Task HandleSecureCommandAsync(
        UdpClient udp,
        Session session,
        ushort command,
        byte version,
        byte[] blob,
        IPEndPoint remote,
        CancellationToken ct)
    {
        var result = SecureEnvelope.Decrypt(blob, session.Keys);
        if (result.Plaintext is null)
        {
            logger.LogWarning("Diarkis {Listener} decrypt failed sid={Sid} cmd=0x{Command:X4}: {Note}",
                _name, session.Sid, command, result.Note);
            return;
        }

        var plaintext = result.Plaintext;
        logger.LogInformation("Diarkis {Listener} cmd=0x{Command:X4} ver={Version} bytes={Length} sid={Sid}{Note}",
            _name, command, version, plaintext.Length, session.Sid,
            result.Note.Length == 0 ? string.Empty : $" note={result.Note}");

        // "players" mode: casual and practice rooms plus their connection rooms go to the coordinators, room
        // commands from anyone they put in a connection room get relayed there.
        if (_realPlayers)
        {
            if (command is CmdCasualRoom or CmdPracticeRoom && coordinator is not null)
            {
                await HandleCasualPlayersAsync(udp, session, command, version, plaintext, ct);
                return;
            }

            // The connection room (22xxx) on the live GameMessage frame, never redirected. A 0x55F0 that is not
            // a game message falls through to the probe redirect below.
            if (command is CmdCasualConnection or CmdPracticeConnection && sessionListener && IsGameMessage(plaintext))
            {
                await HandleConnectionPlayersAsync(udp, session, command, version, plaintext, ct);
                return;
            }

            if (sessionListener && connectionRooms?.IsRoomMember(session.UserId) == true &&
                command is not (CmdInitOrHeartbeat or CmdUdpNotifyHolePunchDone or CmdUdpCheckNatType))
            {
                await HandleSessionRoomAsync(udp, session, command, version, plaintext, ct);
                return;
            }
        }

        switch (command)
        {
            case CmdInitOrHeartbeat:
                await HandleInitOrHeartbeatAsync(udp, session, version, plaintext, remote, ct);
                return;
            case CmdUdpNotifyHolePunchDone when !sessionListener:
                // After the first punch (toward UdpPort) ask for the second (toward UdpSessionPort); then stop.
                if (session.HolePunchRequests < HolePunchRequestsPerSession)
                    await RequestHolePunchAsync(udp, session, SessionAddress, ct);
                return;
            case CmdUdpNotifyHolePunchDone:
                return;
            case CmdUdpCheckNatType:
                return;  // 16 zero bytes; the ACK was already sent
            case CmdCasualConnection when sessionListener && IsGameMessage(plaintext):
                await HandlePracticeConnectionAsync(udp, session, version, plaintext, ct, CmdCasualConnection);
                return;
            case CmdConnectionRoomProbe when sessionListener:
                await SendDatAsync(udp, session, CmdRedirect, 0, 0xFF,
                    [.. RedirectMarker, .. Encoding.ASCII.GetBytes(MatchingAddress)], ct);
                return;
            case CmdPracticeRoom:
                await HandlePracticeRoomAsync(udp, session, version, plaintext, ct);
                return;
            case CmdCasualRoom:
                await HandlePracticeRoomAsync(udp, session, version, plaintext, ct, CmdCasualRoom);
                return;
            case CmdPracticeConnection:
                await HandlePracticeConnectionAsync(udp, session, version, plaintext, ct);
                return;
            case CmdMemberStatus:
                await HandleMemberStatusAsync(udp, session, version, plaintext, ct);
                return;
            case CmdRoomLeave when version == 1:
                // Diarkis built-in RoomLeave (ver 1, cmd 102), sent twice when a match ends (room id + user id,
                // then user id). The Room response switch (sub_140D8DEF0, case 92 = cmd 102) raises the leave
                // event (sub_140D92480) with success = status 1. Unanswered, the client stayed on "now loading"
                // after the match (2026-11-11).
                CaptureCommand(command, version, plaintext);
                logger.LogInformation("Diarkis {Listener} RoomLeave -> success", _name);
                await SendDatAsync(udp, session, CmdRoomLeave, 1, 0x01, [], ct);
                return;
            case CmdRoomRegister when version == 1:
                // Diarkis built-in RoomRegister (ver 1, cmd 115): u32 roomType, then length-prefixed
                // roomID, roomName and metadata JSON (live: type 0, "<room>-conn", the player name,
                // {"rule","ver","created_at","uid","platform"}). The client's Room response switch
                // (sub_140D8DEF0, case 105 = cmd 115) raises the register event (sub_140D97200) with
                // success = status 1 and any payload. Unanswered, the client stayed on "establishing
                // the connection" (live 2026-11-10).
                CaptureCommand(command, version, plaintext);
                logger.LogInformation("Diarkis {Listener} RoomRegister -> success", _name);
                await SendDatAsync(udp, session, CmdRoomRegister, 1, 0x01, [], ct);
                return;
            default:
                logger.LogInformation(
                    "Diarkis {Listener} unhandled cmd=0x{Command:X4} ver={Version} bytes={Length} preview={Preview}",
                    _name, command, version, plaintext.Length,
                    Convert.ToHexString(plaintext.AsSpan(0, Math.Min(plaintext.Length, 96))));
                CaptureCommand(command, version, plaintext);
                return;
        }
    }

    private async Task HandleInitOrHeartbeatAsync(
        UdpClient udp,
        Session session,
        byte version,
        byte[] plaintext,
        IPEndPoint remote,
        CancellationToken ct)
    {
        // Client -> server (sub_140DD2820; breakers decomp diarkis_room_commands.md, "The heartbeat"): bytes 0-7 =
        // the client's clock in ms since 1970, low byte first. Bytes 4-7 are the clock's upper half (A0 01 00 00
        // until Oct 2026, A1 since, A2 since 21 Nov 2026), not a marker. On the first heartbeat of a connection a
        // text list follows (4-byte BE length + ASCII per item): the client's own LOCAL addresses.
        // Server -> client (sub_140DD3D60): [01][time][everything after = the client's own address as text]. That
        // text is the address this server sees; the client recognises itself in a 127 push by it.
        var serverSeen = $"{remote.Address}:{remote.Port}";
        session.ServerSeenAddress = serverSeen;
        if (plaintext.Length > 8)
        {
            if (TryReadTextList(plaintext.AsSpan(8), out var locals))
            {
                session.ClientLocalAddresses = locals;
                logger.LogInformation("Diarkis {Listener} client addresses seen={Seen} local=[{Local}]",
                    _name, serverSeen, string.Join(", ", locals));
            }
            else
            {
                logger.LogWarning("Diarkis {Listener} heartbeat address list unreadable ({Length} bytes after the time): {Hex}",
                    _name, plaintext.Length - 8, SensitiveLog.Hex(plaintext.AsSpan(8)));
            }
        }
        // The connection room (players mode) gets the addresses for the 127 push; no-op for a user in no room.
        if (sessionListener && session.UserId is { } userId && connectionRooms is not null)
            await SendRoomCommandsAsync(udp, connectionRooms.SetEndpoints(userId, serverSeen, session.ClientLocalAddresses), ct);

        // The 8 time bytes go back as received (the client reads them high byte first and only derives its own
        // delay figure from them); a shorter heartbeat is zero-padded, as the client needs at least 9 bytes.
        var time = new byte[8];
        plaintext.AsSpan(0, Math.Min(8, plaintext.Length)).CopyTo(time);
        byte[] reply = [0x01, .. time, .. Encoding.ASCII.GetBytes(serverSeen)];
        await SendDatAsync(udp, session, CmdInitOrHeartbeat, version, 0x01, reply, ct);

        if (!sessionListener && !session.Bootstrapped)
        {
            session.Bootstrapped = true;
            await RequestHolePunchAsync(udp, session, MatchingAddress, ct);
        }
    }

    private Task RequestHolePunchAsync(UdpClient udp, Session session, string address, CancellationToken ct)
    {
        session.HolePunchRequests++;
        var text = Encoding.ASCII.GetBytes(address);
        byte[] request = [(byte)(text.Length >> 8), (byte)text.Length, .. text];
        return SendDatAsync(udp, session, CmdUdpRequestHolePunch, 1, 0xFF, request, ct);
    }

    // A Diarkis text list: items one after another, each a 4-byte BE length + ASCII. False when an item runs past the end.
    private static bool TryReadTextList(ReadOnlySpan<byte> data, out IReadOnlyList<string> items)
    {
        var list = new List<string>();
        items = list;
        while (!data.IsEmpty)
        {
            if (data.Length < 4)
                return false;
            var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data);
            if (length > (uint)(data.Length - 4))
                return false;
            list.Add(Encoding.ASCII.GetString(data.Slice(4, (int)length)));
            data = data[(4 + (int)length)..];
        }
        return true;
    }

    // Research aid: with BREAKER_CAPTURE_DIR set, unhandled commands are saved whole (decrypted).
    private void CaptureCommand(ushort command, byte version, byte[] plaintext)
    {
        var directory = Environment.GetEnvironmentVariable("BREAKER_CAPTURE_DIR");
        if (string.IsNullOrWhiteSpace(directory))
            return;
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory,
                $"{DateTime.Now:HHmmss}_udp_{_name}_cmd{command:X4}_v{version}_{Guid.NewGuid():N}.bin"), plaintext);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Command capture failed");
        }
    }

    // --- practice room (first cut, 2026-11-10) ---
    // Request ids 32xxx, replies 33xxx (= request + 1000), fields from docs/protocol MATCHMAKING_PROTOCOL.md
    // section 5/6. Replies go back as the same Diarkis command, status 1, no 4-byte prefix (to be confirmed live).
    private int _roomCounter;

    // Also serves the casual room (normal matchmaking): the same messages with ids 20000 lower (12xxx/13xxx),
    // live 2026-11-11 (12000 CasualRoomCreate has exactly the fields of 32000).
    private async Task HandlePracticeRoomAsync(UdpClient udp, Session session, byte version, byte[] plaintext, CancellationToken ct,
        ushort b = CmdPracticeRoom)
    {
        CaptureCommand(b, version, plaintext);
        GameMessage request;
        try
        {
            request = GameMessage.Parse(plaintext);
        }
        catch (Exception ex) when (ex is InvalidDataException or MessagePackSerializationException)
        {
            logger.LogWarning(ex, "Diarkis {Listener} practice: unreadable game message", _name);
            return;
        }

        logger.LogInformation("Practice request id={Id} serial={Serial} headerId={HeaderId} data={Data}",
            request.Id, request.Serial, request.HeaderMessageId, request.Data);

        JsonObject body;
        try { body = JsonNode.Parse(request.Data) as JsonObject ?? []; }
        catch (JsonException) { body = []; }

        session.RoomBase = b;
        var k = request.Id - b;   // message number within the family (0 create, 12 role request, 17 open, ...)
        var reply = new JsonObject { ["status"] = 0 };
        switch (k)
        {
            case 0: // RoomCreate -> +1000
            case 1: // RoomJoin -> +1000
                session.PracticeRoomId ??= $"{(b == CmdCasualRoom ? "casual" : "practice")}{Interlocked.Increment(ref _roomCounter):D6}";
                session.PracticeCreate = body;
                reply["roomId"] = session.PracticeRoomId;
                reply["roomKey"] = "0000";
                reply["roomData"] = new JsonObject { ["gameRule"] = body["gameRule"]?.GetValue<int>() ?? 0 };
                reply["rivalBot"] = 1;
                reply["normalRule"] = 1;
                reply["coolDown"] = 1;
                break;
            case 6: // RoomDataGet
                reply["roomData"] = new JsonObject { ["gameRule"] = 0 };
                break;
            case 8: // RoomOwnerGet
                reply["roomId"] = session.PracticeRoomId ?? string.Empty;
                break;
            case 17: // RoomOpen
                reply["battleRoomId"] = $"{session.PracticeRoomId ?? "practice"}-battle";
                break;
        }

        var replyId = request.Id + 1000;
        var json = reply.ToJsonString();
        logger.LogInformation("Practice reply id={Id} data={Data}", replyId, json);
        await SendDatAsync(udp, session, b, version, 0x01, request.Reply(replyId, json), ct);

        // Notifies go through the same response path as the replies: the client's decoder queues both by
        // message id.
        //
        // 32101 member list. After the role request, Join state 22 (0x140815DA0 case 21) waits until the
        // room member list (MatchingModule+0x208, filled from this notify) holds the player's own userId
        // (sub_140806E50 compares it with SysCosmos+0xF8, the login userId). Reader: room id variant of
        // sub_140780D40 -> roomId, roomOwnerUserId, roomMemberList, total, serial (all required);
        // member sub_1407A0420 -> userId, userData, sdpData; userData sub_1407A07C0 -> userName, userRank,
        // userRivalRank, desiredRole, desiredStageId, platform (all required). Live test 2026-11-10.
        if (k == 12)
        {
            session.PracticeDesire = body;
            await SendPracticeMembersAsync(udp, session, version, request, ct);
        }

        // 32005 member data set: the client sends its current sdpData (e.g. "able_rematch":true, which the
        // room creation sdpData had as false). The lobby menu (sub_1409C0070) shows start only when every
        // member has sdp able_rematch (entry +0x1A0 = sdp +0x110, parser sub_140800990) and the can-open
        // flag (+0x1BA, set by 32120); otherwise MenuMatchCasual+0x88 = 3 and start is hidden (live
        // 2026-11-10). So store it, re-send the member list, then 32120 again.
        if (k == 5)
        {
            if (body["sdpData"]?.GetValue<string>() is { Length: > 0 } sdp)
                session.PracticeSdp = sdp;
            await SendPracticeMembersAsync(udp, session, version, request, ct);
            await SendPracticeCanOpenAsync(udp, session, version, request, ct);
        }

        // After the owner sets the practice rules (32026): echo them to the room (32126 ChangePracticeRule)
        // and tell the owner the room may be opened (32120 ProtocolNotifyPracticeCanOpen {roomId};
        // PracticeMatchingModule slot 74 sub_140802F30 sets +0x1BA on every member entry).
        if (b == CmdPracticeRoom && k == 26)
        {
            var rule = new JsonObject
            {
                ["roomId"] = session.PracticeRoomId ?? string.Empty,
                ["rivalBot"] = body["rivalBot"]?.GetValue<int>() ?? 1,
                ["normalRule"] = body["normalRule"]?.GetValue<int>() ?? 0,
                ["coolDown"] = body["coolDown"]?.GetValue<int>() ?? 0,
            };
            var ruleJson = rule.ToJsonString();
            logger.LogInformation("Practice push id=32126 data={Data}", ruleJson);
            await SendDatAsync(udp, session, b, version, 0x01, request.Reply(b + 126, ruleJson), ct);

            // Trial Match = the practice room with rivalBot 0 / normalRule 1 (live 2026-11-11). The room menu
            // (MenuMatchCasual, sub_1409C0070 / vfunc_4_2) only allows start when the member list holds 8
            // ("You need eight players for a trial match."), so the room is filled with 7 bot members.
            session.PracticeTrial = (body["rivalBot"]?.GetValue<int>() ?? 1) == 0;
            await SendPracticeMembersAsync(udp, session, version, request, ct);
            await SendPracticeCanOpenAsync(udp, session, version, request, ct);
        }

        // Practice against the bot has no other players to wait for: once the room is opened (32017),
        // tell the client the match is found (32105 ProtocolNotifyPracticeRoomOnMatchingComplete).
        // Rules (MATCHMAKING_PROTOCOL.md section 8): all five keys present; roleList entries {userId, role}
        // for members the client knows (here only the player; Possible_ the bot is added by the client from
        // rivalBot); stageId must be a stage the client knows (we echo desiredStageId, e.g. "1000").
        // The client accepts it only in matching states 0/14/15, so it goes out after a short delay.
        if (k == 17)
        {
            // 32118 ProtocolNotifyPracticeOpenRoom {roomId}: the Open module (0x14081E030, state 4) waits
            // for both the 33017 reply (+0x2C) and this notify (+0x2D); after 30 s without both it fails
            // with error 1402 (client showed 330001402, "the room was not made public"; live 2026-11-10).
            var openJson = new JsonObject { ["roomId"] = session.PracticeRoomId ?? string.Empty }.ToJsonString();
            logger.LogInformation("Practice push id=32118 data={Data}", openJson);
            await SendDatAsync(udp, session, b, version, 0x01, request.Reply(b + 118, openJson), ct);

            // Normal matchmaking: 12017 is "begin matchmaking". The match is only found by the autofill
            // timer (CasualAutofillAfter from here, after the search room below), never at once (2026-11-11: an immediate 12105 plus the later one left the
            // client loading forever).
            if (b == CmdCasualRoom)
            {
                // The battle room (the search) is joined at once with only the party in it, so the client
                // shows the search instead of "communicating with server" while the autofill timer runs
                // (2026-11-11, project lead: matchmaking should search for players until the 30 s pass).
                await SendPracticeMembersAsync(udp, session, version, request, ct, $"{session.PracticeRoomId ?? "casual"}-battle");
                StartCasualAutofill(udp, session, version, request, ct);
                return;
            }

            var desire = session.PracticeDesire ?? [];
            var role = desire["desiredRole"]?.GetValue<int>() ?? 1;
            var stageId = desire["desiredStageId"]?.GetValue<string>() ?? "1000";
            if (stageId == "unselected")
                stageId = "1000";
            var matched = new JsonObject
            {
                ["roleList"] = TrialRoleList(session, request.UserId, role),
                ["battleRoomId"] = $"{session.PracticeRoomId ?? "practice"}-battle",
                ["stageId"] = stageId,
                ["rivalPriorityPoint"] = 0,
                ["patrollerPriorityPoint"] = 0,
            };
            var matchedJson = matched.ToJsonString();
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
                logger.LogInformation("Practice push id=32105 data={Data}", matchedJson);
                await SendDatAsync(udp, session, b, version, 0x01, request.Reply(b + 105, matchedJson), ct);
            }, ct);
        }
    }

    // --- practice connection room (first cut, 2026-11-10) ---
    // After match found the client asks battle/get_connection_server_info, connects to the session listener
    // and sends Diarkis command 42000 (0xA410) with CSMS game messages: 42000 CreateConnectionRoom
    // {connectionRoomId} (live: the practice roomId) -> 43000 {status, diarkisRoomId}; 42001 Join -> 43001;
    // 42004 UpdateMatchedSdp {connectionRoomId, sdpData} -> 43004; 42005 CheckBattleFinish -> 43005
    // {status, userList}. Unanswered 42000 ended in error 330001402 ("room was not made public").
    // After the create / join reply, 42100 BattleRoomAllJoined {roomMemberList: [{userId}]} (the bot is not
    // a member).
    private async Task HandlePracticeConnectionAsync(UdpClient udp, Session session, byte version, byte[] plaintext, CancellationToken ct,
        ushort cb = CmdPracticeConnection)
    {
        CaptureCommand(cb, version, plaintext);
        GameMessage request;
        try
        {
            request = GameMessage.Parse(plaintext);
        }
        catch (Exception ex) when (ex is InvalidDataException or MessagePackSerializationException)
        {
            logger.LogWarning(ex, "Diarkis {Listener} connection room: unreadable game message", _name);
            return;
        }

        logger.LogInformation("Connection request id={Id} serial={Serial} data={Data}", request.Id, request.Serial, request.Data);

        JsonObject body;
        try { body = JsonNode.Parse(request.Data) as JsonObject ?? []; }
        catch (JsonException) { body = []; }

        var ck = request.Id - cb;
        var reply = new JsonObject { ["status"] = 0 };
        switch (ck)
        {
            case 0:
            case 1:
                reply["diarkisRoomId"] = $"{body["connectionRoomId"]?.GetValue<string>() ?? "practice"}-conn";
                break;
            case 5:
                reply["userList"] = new JsonArray(new JsonObject { ["userId"] = request.UserId, ["isBattleFinished"] = false });
                break;
        }

        var replyId = request.Id + 1000;
        var json = reply.ToJsonString();
        logger.LogInformation("Connection reply id={Id} data={Data}", replyId, json);
        await SendDatAsync(udp, session, cb, version, 0x01, request.Reply(replyId, json), ct);

        // 42100 sets Matching+0x120 (optional, flag +0x140; slot 81 0x140819DB0). Matching state 4 waits for
        // +0x1D0 (43000 reply) and +0x140, and only then moves on to the SDP update (42004, state 6), so the
        // notify goes right after the create / join reply (live 2026-11-10: stuck in state 4).
        if (ck is 0 or 1)
        {
            var joined = new JsonObject
            {
                ["roomMemberList"] = new JsonArray(new JsonObject { ["userId"] = request.UserId }),
            }.ToJsonString();
            logger.LogInformation("Connection push id=42100 data={Data}", joined);
            await SendDatAsync(udp, session, cb, version, 0x01, request.Reply(cb + 100, joined), ct);
        }
    }

    // With battleRoomId set it sends the casual battle-room list instead (12102
    // ProtocolNotifyCasualBattleRoomOnMemberDataChange, player only): the casual Matching module checks every
    // roleList userId against this list (CasualMatchingModule +0x360, filled by callback slot 49 0x140802DD0 ->
    // 0x14080C660) and fails with error 1620 when a member is missing (live 2026-11-11, error 320001620).
    private async Task SendPracticeMembersAsync(
        UdpClient udp, Session session, byte version, GameMessage request, CancellationToken ct,
        string? battleRoomId = null, bool withBots = false)
    {
        var create = session.PracticeCreate ?? [];
        var desire = session.PracticeDesire ?? [];
        var member = new JsonObject
        {
            ["userId"] = request.UserId,
            ["userData"] = new JsonObject
            {
                ["userName"] = create["userName"]?.GetValue<string>() ?? "Player",
                ["userRank"] = create["userRank"]?.GetValue<int>() ?? 1,
                ["userRivalRank"] = create["userRivalRank"]?.GetValue<int>() ?? 1,
                ["desiredRole"] = desire["desiredRole"]?.GetValue<int>() ?? 1,
                ["desiredStageId"] = desire["desiredStageId"]?.GetValue<string>() ?? "unselected",
                ["platform"] = 3,
            },
            ["sdpData"] = session.PracticeSdp ?? create["sdpData"]?.GetValue<string>() ?? string.Empty,
        };
        var list = new JsonArray(member);
        // Bots join the practice room list in a Trial Match, and the battle-room list (the search, never the
        // party) when the casual autofill fires, so the search screen counts them (8/8).
        if ((session.PracticeTrial && battleRoomId is null) || withBots)
        {
            var playerRole = desire["desiredRole"]?.GetValue<int>() ?? 1;
            foreach (var bot in TrialBots(playerRole, casual: session.RoomBase == CmdCasualRoom))
                list.Add(bot.Member);
        }

        // The list arrives in pages: total = number of pages, serial = this page (1-based). The client
        // (sub_140806A90) keeps a slot per page, appends each page's members, and applies the list once all
        // pages are in; a serial above total is dropped (counting serial up across lists made every list
        // after the first be ignored, live 2026-11-10). One member per page: a single 8-member message was
        // 4410 bytes, the client never ACKed it and dropped the connection (error 330000104, 2026-11-11).
        var pages = list.Select(m => m!.DeepClone()).ToList();
        for (var page = 0; page < pages.Count; page++)
        {
            var members = new JsonObject
            {
                [battleRoomId is null ? "roomId" : "battleRoomId"] = battleRoomId ?? session.PracticeRoomId ?? string.Empty,
                ["roomOwnerUserId"] = request.UserId,
                ["roomMemberList"] = new JsonArray(pages[page]),
                ["total"] = pages.Count,
                ["serial"] = page + 1,
            };
            var json = members.ToJsonString();
            var id = session.RoomBase + (battleRoomId is null ? 101 : 102);
            logger.LogInformation("Room push id={Id} page {Page}/{Total} data={Data}", id, page + 1, pages.Count, json);
            await SendDatAsync(udp, session, session.RoomBase, version, 0x01, request.Reply(id, json), ct);
        }
    }

    // The 7 bot members of a Trial Match room. One wants to be the Raider unless the player does (desiredRole:
    // 0 Raider / 1 Survivor, MATCHMAKING_PROTOCOL.md section 3); the rest are survivors. Member layout as read
    // by the client: userId, userData {userName, userRank, userRivalRank, desiredRole, desiredStageId,
    // platform}, sdpData (JSON text; able_rematch true or the menu blocks start).
    // Casual role numbers are 10 Raider / 11 Survivor (live 2026-11-11: desiredRole 11 as survivor); the client
    // maps 0/10/20 to Raider and 1/11/21 to Survivor (sub_140806820).
    private static IEnumerable<(string UserId, int Role, JsonObject Member)> TrialBots(int playerRole, bool casual = false)
    {
        var playerIsRaider = playerRole % 10 == 0;
        var roleBase = casual ? 10 : 0;
        for (var i = 1; i <= 7; i++)
        {
            var userId = $"BOT{i:D29}";
            var name = $"BOT {i}";
            var role = roleBase + (i == 1 && !playerIsRaider ? 0 : 1);
            var sdp = new JsonObject
            {
                ["player_level"] = 1,
                ["p2p_room_id"] = string.Empty,
                ["p2p_uid"] = userId,
                ["platform"] = 3,
                ["pf_uid"] = "0",
                ["patroller_name"] = role % 10 == 0 ? "RAIDER" : "SURVIVOR",
                ["account_name"] = name,
                ["able_rematch"] = true,
                ["prac_update"] = false,
            };
            var member = new JsonObject
            {
                ["userId"] = userId,
                ["userData"] = new JsonObject
                {
                    ["userName"] = name,
                    ["userRank"] = 1,
                    ["userRivalRank"] = 1,
                    ["desiredRole"] = role,
                    ["desiredStageId"] = "unselected",
                    ["platform"] = 3,
                },
                ["sdpData"] = sdp.ToJsonString(),
            };
            yield return (userId, role, member);
        }
    }

    // Match-found role list: only the player, also in a Trial Match. With the 7 bot members in it the client
    // went on to wait for their connection data / P2P links in the connection room ("establishing the
    // connection", 2026-11-11). The bots are only needed in the room list (the 8-member start check); in the
    // match they are added locally by the client DLL (PracticeBots, survivor_bots=7), as in practice.
    private static JsonArray TrialRoleList(Session session, string playerUserId, int playerRole)
    {
        _ = session;
        return new JsonArray(new JsonObject { ["userId"] = playerUserId, ["role"] = playerRole });
    }

    private async Task HandleMemberStatusAsync(UdpClient udp, Session session, byte version, byte[] plaintext, CancellationToken ct)
    {
        GameMessage request;
        try
        {
            request = GameMessage.Parse(plaintext);
        }
        catch (Exception ex) when (ex is InvalidDataException or MessagePackSerializationException)
        {
            logger.LogWarning(ex, "Diarkis {Listener} member status: unreadable game message", _name);
            return;
        }

        var ids = JsonNode.Parse(request.Data)!["useridList"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
        var results = new JsonArray();
        lock (_gate)
        {
            foreach (var id in ids)
                results.Add(new JsonObject
                {
                    ["userId"] = id,
                    ["userStatus"] = _presence.IsOnline(id) ? 1 : 0
                });
        }

        var json = new JsonObject { ["status"] = 0, ["resultList"] = results }.ToJsonString();
        logger.LogInformation("Member status reply data={Data}", json);
        await SendDatAsync(udp, session, CmdMemberStatus, version, 0x01, request.Reply(request.Id + 1000, json), ct);
    }

    private static bool IsGameMessage(byte[] plaintext) =>
        plaintext.Length >= 4 && plaintext[0] == (byte)'C' && plaintext[1] == (byte)'S' && plaintext[2] == (byte)'M' && plaintext[3] == (byte)'S';

    // Normal matchmaking autofill (experiment, 2026-11-11). After the role request the room waits for real
    // players; once CasualAutofillAfter has passed without any, the room is filled with the 7 bot members (paged
    // member list, as in Trial Match) and the match is found with only the player in the role list. The client
    // DLL adds the bots (and a Raider bot when the player is a survivor) in the match.
    private void StartCasualAutofill(UdpClient udp, Session session, byte version, GameMessage request, CancellationToken ct)
    {
        if (session.CasualAutofillStarted)
            return;
        session.CasualAutofillStarted = true;
        logger.LogInformation("Casual matchmaking: waiting {Seconds} s for players before filling with bots", CasualAutofillAfter.TotalSeconds);
        _ = Task.Run(async () =>
        {
            await Task.Delay(CasualAutofillAfter, ct);
            // The casual room is the player's party: bots must not join it (2026-11-11, project lead: "the bots
            // cannot be in the same party as me"). No bot members here; the match is found with only the party
            // and the client DLL adds the bots inside the match.
            logger.LogInformation("Casual matchmaking: {Seconds} s passed with no players, starting the match with bots", CasualAutofillAfter.TotalSeconds);

            var desire = session.PracticeDesire ?? [];
            var role = desire["desiredRole"]?.GetValue<int>() ?? 1;
            var stageId = desire["desiredStageId"]?.GetValue<string>() ?? "1000";
            if (stageId == "unselected")
                stageId = "1000";
            var battleRoomId = $"{session.PracticeRoomId ?? "casual"}-battle";
            await SendPracticeMembersAsync(udp, session, version, request, ct, battleRoomId, withBots: true);
            await Task.Delay(TimeSpan.FromSeconds(2), ct);   // let the 8/8 show before the match is found
            var matched = new JsonObject
            {
                ["roleList"] = TrialRoleList(session, request.UserId, role),
                ["battleRoomId"] = battleRoomId,
                ["stageId"] = stageId,
                ["rivalPriorityPoint"] = 0,
                ["patrollerPriorityPoint"] = 0,
            };
            var matchedJson = matched.ToJsonString();
            await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
            logger.LogInformation("Casual push id={Id} data={Data}", CmdCasualRoom + 105, matchedJson);
            await SendDatAsync(udp, session, CmdCasualRoom, version, 0x01, request.Reply(CmdCasualRoom + 105, matchedJson), ct);

            // 12119 CreateConnectionRoom {connectionRoomId, serverIp, serverPort}: in normal matchmaking the
            // client stores it (Matching slot 73, 0x140819F40 -> +0xD0/+0xF0/+0x110, flag +0x118) and the
            // non-host branch of Matching state 3 needs it. The practice host never needed 32119.
            var connection = new JsonObject
            {
                ["connectionRoomId"] = session.PracticeRoomId ?? "casual",
                ["serverIp"] = _options.UdpHost,
                ["serverPort"] = _options.UdpSessionPort,
            }.ToJsonString();
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            logger.LogInformation("Casual push id={Id} data={Data}", CmdCasualRoom + 119, connection);
            await SendDatAsync(udp, session, CmdCasualRoom, version, 0x01, request.Reply(CmdCasualRoom + 119, connection), ct);
        }, ct);
    }

    private async Task SendPracticeCanOpenAsync(
        UdpClient udp, Session session, byte version, GameMessage request, CancellationToken ct)
    {
        var json = new JsonObject { ["roomId"] = session.PracticeRoomId ?? string.Empty }.ToJsonString();
        logger.LogInformation("Room push id={Id} data={Data}", session.RoomBase + 120, json);
        await SendDatAsync(udp, session, session.RoomBase, version, 0x01, request.Reply(session.RoomBase + 120, json), ct);
    }

    // --- clear-text 0x0C0C directory ---

    private async Task HandleDirectoryAsync(UdpClient udp, byte[] data, IPEndPoint remote, CancellationToken ct)
    {
        var declaredLength = (data[8] << 8) | data[9];
        if (declaredLength != data.Length - 10)
        {
            LogUnclassified(remote, data, "invalid directory length");
            return;
        }

        // Answer with the session host; the flag flips between query (00 00) and answer (0F 0F).
        var payload = Encoding.ASCII.GetBytes(SessionAddress);
        var response = new byte[10 + payload.Length];
        if (data[0] == 0 && data[1] == 0)
        {
            response[0] = 0x0F;
            response[1] = 0x0F;
        }
        DirectoryCommand.CopyTo(response, 2);
        response[8] = (byte)(payload.Length >> 8);
        response[9] = (byte)payload.Length;
        payload.CopyTo(response, 10);
        await SendAsync(udp, response, remote, ct);
    }

    // --- real-player matchmaking ("players" mode), from the matchmaking restoration (PR #6) ---

    // Casual matchmaking (12xxx) for real players, on the live GameMessage frame like bots mode. The coordinator
    // decides what to send; every frame to a target reuses that target's latest request header (user id, serial).
    private async Task HandleCasualPlayersAsync(
        UdpClient udp, Session session, ushort command, byte version, byte[] plaintext, CancellationToken ct)
    {
        CaptureCommand(command, version, plaintext);
        GameMessage msg;
        try
        {
            msg = GameMessage.Parse(plaintext);
        }
        catch (Exception ex) when (ex is InvalidDataException or MessagePackSerializationException)
        {
            logger.LogWarning(ex, "Diarkis {Listener} casual: unreadable game message", _name);
            return;
        }

        if (!ClaimsOwnUser(session, msg.UserId, msg.Id))
            return;
        session.UserId = msg.UserId;
        _presence.Open(PresenceKey(session), msg.UserId);
        session.Platform = 3;
        session.LastCasualRequest = msg;
        session.LastCasualVersion = version;
        logger.LogInformation("Casual request id={Id} serial={Serial} user={User} data={Data}",
            msg.Id, msg.Serial, SensitiveLog.Id(msg.UserId), SensitiveLog.Data(msg.Data));

        IReadOnlyList<OutgoingCsms> messages;
        try
        {
            messages = coordinator!.Handle(new CsmsPacket(msg.UserId, 3, (uint)msg.Id, "025348", msg.Data, false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never leave the client waiting: answer a rejected casual request with a plain status 0.
            logger.LogWarning(ex, "Diarkis {Listener} casual request {Id} rejected; answering status 0", _name, msg.Id);
            if (msg.Id - command is >= 0 and <= 99)
                await TrySendCasualAsync(udp,
                    new OutgoingCsms(msg.UserId, 3, (uint)msg.Id + 1000, "{\"status\":0}", Push: false), ct);
            return;
        }

        await SendCasualAsync(udp, messages, ct);
    }

    // Frames each coordinator message with its target's latest request header and sends it. Never call this
    // while holding _gate. Messages up to the first nonzero Delay go out now; the rest follow in order on a
    // background task (each waits its Delay after the previous one). One failed send is logged and skipped,
    // never abandoning the rest; a target with no live session at send time is skipped.
    private async Task SendCasualAsync(UdpClient udp, IReadOnlyList<OutgoingCsms> messages, CancellationToken ct)
    {
        var split = 0;
        while (split < messages.Count && messages[split].Delay <= TimeSpan.Zero)
            split++;
        foreach (var message in messages.Take(split))
            await TrySendCasualAsync(udp, message, ct);
        if (split == messages.Count)
            return;

        var later = messages.Skip(split).ToArray();
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var message in later)
                {
                    if (message.Delay > TimeSpan.Zero)
                        await Task.Delay(message.Delay, ct);
                    await TrySendCasualAsync(udp, message, ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Delayed casual dispatch failed");
            }
        }, CancellationToken.None);
    }

    private async Task TrySendCasualAsync(UdpClient udp, OutgoingCsms message, CancellationToken ct)
    {
        try
        {
            // A delayed match message of a group that dissolved meanwhile is stale (called outside _gate).
            if (message.GroupId is { } groupId && coordinator?.IsInGroup(message.TargetUserId, groupId) != true)
            {
                logger.LogInformation("stale match message {Id} to {User} skipped", message.SubId, message.TargetUserId);
                return;
            }

            foreach (var target in SessionsOf(message.TargetUserId))
            {
                if (target.LastCasualRequest is not { } header)
                {
                    logger.LogWarning("Casual push id={Id} skipped: user {User} has no request to take a header from",
                        message.SubId, message.TargetUserId);
                    continue;
                }

                logger.LogInformation("Casual send id={Id} user={User} data={Data}", message.SubId, SensitiveLog.Id(message.TargetUserId), SensitiveLog.Data(message.Data));
                await SendDatAsync(udp, target, message.SubId >= 30000 ? CmdPracticeRoom : CmdCasualRoom, target.LastCasualVersion, 0x01,
                    header.Reply((int)message.SubId, message.Data), ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Casual send id={Id} to user {User} failed", message.SubId, SensitiveLog.Id(message.TargetUserId));
        }
    }

    // Players-mode connection room (22xxx) on the session listener, on the live GameMessage frame (live run
    // 20261129-224706: the host's 22000 {connectionRoomId} is a GameMessage). The coordinator decides what to
    // send; every frame to a target reuses that target's latest 22xxx header. A player the coordinator does not
    // know (no match, no room) gets the live-accepted single-player answer of bots mode.
    private async Task HandleConnectionPlayersAsync(
        UdpClient udp, Session session, ushort command, byte version, byte[] plaintext, CancellationToken ct)
    {
        GameMessage msg;
        try
        {
            msg = GameMessage.Parse(plaintext);
        }
        catch (Exception ex) when (ex is InvalidDataException or MessagePackSerializationException)
        {
            CaptureCommand(command, version, plaintext);
            logger.LogWarning(ex, "Diarkis {Listener} connection room: unreadable game message", _name);
            return;
        }

        if (!ClaimsOwnUser(session, msg.UserId, msg.Id))
            return;
        session.UserId = msg.UserId;
        _presence.Open(PresenceKey(session), msg.UserId);
        session.Platform = 3;
        session.LastConnectionRequest = msg;
        session.LastConnectionVersion = version;
        logger.LogInformation("Connection request id={Id} serial={Serial} user={User} bytes={Length}",
            msg.Id, msg.Serial, ShortId(msg.UserId), msg.Data.Length);
        logger.LogDebug("Connection request id={Id} data={Data}", msg.Id, msg.Data);

        if (connectionRooms?.Owns(msg.UserId) != true)
        {
            logger.LogInformation("Connection request id={Id} from {User}: no match or room, single-player answer",
                msg.Id, ShortId(msg.UserId));
            await HandlePracticeConnectionAsync(udp, session, version, plaintext, ct, command);   // captures it
            return;
        }

        CaptureCommand(command, version, plaintext);
        IReadOnlyList<OutgoingCsms> messages;
        IReadOnlyList<OutgoingRoomCommand> resync;
        try
        {
            messages = connectionRooms.Handle(new CsmsPacket(msg.UserId, 3, (uint)msg.Id, "025348", msg.Data, false));
            // The addresses from this session's heartbeats (it usually precedes the attach), for the 127 push.
            resync = connectionRooms.SetEndpoints(msg.UserId, session.ServerSeenAddress, session.ClientLocalAddresses);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never leave the client waiting: answer a rejected connection request with a plain status 0.
            logger.LogWarning(ex, "Diarkis {Listener} connection request {Id} rejected; answering status 0", _name, msg.Id);
            if (msg.Id - command is >= 0 and <= 99)
                await SendConnectionAsync(udp,
                    [new OutgoingCsms(msg.UserId, 3, (uint)msg.Id + 1000, "{\"status\":0}", Push: false)], ct);
            return;
        }

        await SendConnectionAsync(udp, messages, ct);
        await SendRoomCommandsAsync(udp, resync, ct);
    }

    // The 22xxx twin of TrySendCasualAsync: frames each message with its target's latest 22xxx request header
    // (command 22000, status 1, as bots mode does) and sends it. A target with no header is skipped and logged;
    // one failed send is logged and skipped. Never call this while holding _gate.
    private async Task SendConnectionAsync(UdpClient udp, IReadOnlyList<OutgoingCsms> messages, CancellationToken ct)
    {
        foreach (var message in messages)
        {
            try
            {
                foreach (var target in SessionsOf(message.TargetUserId))
                {
                    if (target.LastConnectionRequest is not { } header)
                    {
                        logger.LogWarning("Connection push id={Id} skipped: user {User} has no request to take a header from",
                            message.SubId, ShortId(message.TargetUserId));
                        continue;
                    }

                    logger.LogInformation("Connection send id={Id} user={User} bytes={Length}",
                        message.SubId, ShortId(message.TargetUserId), message.Data.Length);
                    logger.LogDebug("Connection send id={Id} data={Data}", message.SubId, message.Data);
                    await SendDatAsync(udp, target, message.SubId >= 40000 ? CmdPracticeConnection : CmdCasualConnection, target.LastConnectionVersion, 0x01,
                        header.Reply((int)message.SubId, message.Data), ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Connection send id={Id} to user {User} failed", message.SubId, ShortId(message.TargetUserId));
            }
        }
    }

    // The login token is a credential: new log lines keep its first 8 characters.
    private static string ShortId(string userId) => userId.Length <= 8 ? userId : userId[..8];

    // Review I3: a game message's header user must be the user these session keys were issued to (when the keys are
    // bound; see SessionKeyRegistry). Otherwise one logged-in client could queue or attach as any number of users.
    private bool ClaimsOwnUser(Session session, string userId, int messageId)
    {
        var bound = session.BoundUser;
        if (bound is null || string.Equals(bound, userId, StringComparison.Ordinal))
            return true;
        logger.LogWarning("Diarkis {Listener} sid={Sid}: message {Id} claims user {Claimed}, but its keys belong to {Bound}; dropped",
            _name, session.Sid, messageId, SensitiveLog.Id(userId), SensitiveLog.Id(bound));
        return false;
    }

    private async Task HandleSessionRoomAsync(
        UdpClient udp, Session session, ushort command, byte version, byte[] plaintext, CancellationToken ct)
    {
        try
        {
            // The coordinator reads the decrypted command body.
            var request = new CommandEnvelope(version, command, null, plaintext.Length, plaintext, 0);
            await SendRoomCommandsAsync(udp, connectionRooms!.HandleRoomCommand(session.UserId ?? string.Empty, request), ct);
        }
        catch (InvalidDataException ex)
        {
            logger.LogWarning(ex, "Diarkis {Listener} invalid session-room cmd={Command} from {Remote}", _name, command, session.Remote);
            // The bytes we could not parse are the evidence for fixing the parser (saved with BREAKER_CAPTURE_DIR set).
            CaptureCommand(command, version, plaintext);
            logger.LogWarning("Diarkis {Listener} session-room cmd={Command} plaintext ({Length} bytes): {Hex}",
                _name, command, plaintext.Length, SensitiveLog.Hex(plaintext));
        }
    }

    private async Task SendRoomCommandsAsync(UdpClient udp, IReadOnlyList<OutgoingRoomCommand> messages, CancellationToken ct)
    {
        foreach (var message in messages)
        {
            foreach (var target in SessionsOf(message.TargetUserId))
            {
                var envelope = DiarkisPacketFactory.BuildEnvelope(message.Command, message.Version, message.Status, message.Plaintext, target.Keys);
                if (message.Reliable)
                    await SendBodyAsync(udp, target, envelope, ct);
                else
                    await SendEnvelopeAsync(udp, target, envelope, DiarkisDatagramType.Unreliable, ct);
            }
        }
    }

    private Session[] SessionsOf(string userId)
    {
        lock (_gate)
            return _sessions.Values.Where(x => x.UserId == userId).ToArray();
    }

    // --- sending ---

    private Task SendDatAsync(
        UdpClient udp,
        Session session,
        ushort command,
        byte version,
        byte status,
        byte[] plaintext,
        CancellationToken ct)
    {
        var envelope = DiarkisPacketFactory.BuildEnvelope(command, version, status, plaintext, session.Keys);
        logger.LogInformation("Diarkis {Listener} TX cmd=0x{Command:X4} bytes={Length} sid={Sid}",
            _name, command, plaintext.Length, session.Sid);
        return SendEnvelopeAsync(udp, session, envelope, DiarkisDatagramType.Reliable, ct);
    }

    /// <summary>
    /// Real-player path: a command envelope larger than one datagram chunk goes out as FF FE FD FC fragments,
    /// each its own reliable DAT (captured server fragmentation).
    /// </summary>
    private async Task SendBodyAsync(UdpClient udp, Session session, byte[] envelope, CancellationToken ct)
    {
        if (envelope.Length <= MaxFragmentChunkBytes)
        {
            await SendEnvelopeAsync(udp, session, envelope, DiarkisDatagramType.Reliable, ct);
            return;
        }

        ushort fragmentSequence;
        lock (_gate)
            fragmentSequence = session.FragmentSequence++;
        foreach (var fragment in Fragmentation.Split(fragmentSequence, envelope, MaxFragmentChunkBytes))
            await SendEnvelopeAsync(udp, session, fragment, DiarkisDatagramType.Reliable, ct);
    }

    private Task SendEnvelopeAsync(UdpClient udp, Session session, byte[] envelope, DiarkisDatagramType type, CancellationToken ct)
    {
        if (type == DiarkisDatagramType.Unreliable && envelope.Length > MaxFragmentChunkBytes)
            throw new InvalidDataException("Unreliable Diarkis payload exceeds the datagram limit.");

        int sequence;
        IPEndPoint remote;
        lock (_gate)
        {
            sequence = session.NextSequence;
            session.NextSequence = (session.NextSequence + 1) & 0xFFFFFF;
            if (type == DiarkisDatagramType.Reliable)
                session.Unacked[sequence] = envelope;
            remote = session.Remote;
        }

        return SendAsync(udp, DiarkisPacketFactory.Combine(DatagramHeader.Pack(sequence, (byte)type), envelope), remote, ct);
    }

    private async Task RetransmitLoopAsync(UdpClient udp, CancellationToken ct)
    {
        // Unacknowledged DATs are resent as type 5 with the same sequence and body every 0.5 s,
        // no backoff (captures: teardown). Idle sessions are dropped.
        using var timer = new PeriodicTimer(_retransmitInterval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                await RetransmitTickAsync(udp, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad iteration must not stop resends, keepalives, the idle sweep and the fill for everyone.
                logger.LogWarning(ex, "Diarkis {Listener} retransmit tick failed; continuing", _name);
            }
        }
    }

    private async Task RetransmitTickAsync(UdpClient udp, CancellationToken ct)
    {
        {
            List<(byte[] Packet, IPEndPoint Remote)> resend = [];
            List<Session> keepalive = [];
            List<OutgoingCsms> notices = [];
            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                coordinator?.Expire(now);
                // Idle sessions are dropped before Tick, so no match forms with a player being dropped. Messages
                // for the rest of their match (12116) are collected here and sent below after leaving the lock.
                foreach (var (sid, session) in _sessions.ToArray())
                {
                    if (now - session.LastSeen > IdleTimeout)
                    {
                        _sessions.Remove(sid);
                        _presence.Close(PresenceKey(session));
                        notices.AddRange(RemoveUserIfLastSession(session));
                        LeaveConnectionRoomIfLastSession(session);
                        logger.LogInformation("Diarkis {Listener} session timed out sid={Sid}", _name, sid);
                        continue;
                    }

                    // While a player waits in the real-player queue, the server pushes "Timeout" every 5 s
                    // (captured queue keepalive).
                    if (!sessionListener && coordinator?.IsWaiting(session.UserId) == true && now >= session.NextQueueKeepalive)
                    {
                        session.NextQueueKeepalive = now + QueueKeepaliveInterval;
                        keepalive.Add(session);
                    }

                    foreach (var (sequence, envelope) in session.Unacked)
                    {
                        resend.Add((DiarkisPacketFactory.Combine(DatagramHeader.Pack(sequence, (byte)DiarkisDatagramType.Retransmit), envelope), session.Remote));
                        var count = session.ResendCounts.TryGetValue(sequence, out var c) ? c + 1 : 1;
                        session.ResendCounts[sequence] = count;
                        if (count <= 3 || count % 20 == 0)
                            logger.LogInformation("Diarkis {Listener} RESEND seq={Sequence} cmd=0x{Command:X4} attempt={Count} sid={Sid}",
                                _name, sequence, EnvelopeCommand(envelope), count, sid);
                    }
                }

                // Matches the fill timer forms, after the sweep above: sent below with the 12116 notices.
                if (coordinator is not null)
                    notices.AddRange(coordinator.Tick(now));
            }

            await SendCasualAsync(udp, notices, ct);

            foreach (var (packet, remote) in resend)
            {
                try { await SendAsync(udp, packet, remote, ct); }
                catch (SocketException ex) { logger.LogDebug(ex, "Resend to {Remote} failed", remote); }
            }

            foreach (var session in keepalive)
            {
                try { await SendDatAsync(udp, session, CmdQueueKeepalive, 1, 0xFF, Encoding.ASCII.GetBytes("Timeout"), ct); }
                catch (SocketException ex) { logger.LogDebug(ex, "Queue keepalive to {Remote} failed", session.Remote); }
            }
        }
    }

    private static int EnvelopeCommand(byte[] envelope) =>
        envelope.Length >= 10 ? (envelope[8] << 8) | envelope[9] : -1;

    private void LogAcked(Session session, int sequence, byte[] envelope)
    {
        var command = EnvelopeCommand(envelope);
        if (command != CmdInitOrHeartbeat)
            logger.LogInformation("Diarkis {Listener} ACKED by client seq={Sequence} cmd=0x{Command:X4} sid={Sid}",
                _name, sequence, command, session.Sid);
    }

    private static Task SendAsync(UdpClient udp, byte[] data, IPEndPoint remote, CancellationToken ct) =>
        udp.SendAsync(data, remote, ct).AsTask();

    private static void IgnoreConnectionResets(UdpClient udp)
    {
        // On Windows an ICMP "port unreachable" from a closed client makes the next ReceiveAsync throw;
        // SIO_UDP_CONNRESET off keeps one gone client from disturbing the others.
        if (!OperatingSystem.IsWindows())
            return;
        const int SioUdpConnReset = unchecked((int)0x9800000C);
        try { udp.Client.IOControl(SioUdpConnReset, [0, 0, 0, 0], null); }
        catch (SocketException) { }
    }

    private void LogUnclassified(IPEndPoint remote, byte[] data, string reason) =>
        logger.LogInformation(
            "Diarkis {Listener} unclassified packet from={Remote} bytes={Length} reason={Reason} preview={Preview}",
            _name,
            remote,
            data.Length,
            reason,
            Convert.ToHexString(data.AsSpan(0, Math.Min(data.Length, 96))));
}
