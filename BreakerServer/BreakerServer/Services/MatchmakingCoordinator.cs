using System.Text.Json;
using System.Text.Json.Nodes;
using BreakerServer.Configuration;
using BreakerServer.Infrastructure;
using BreakerServer.Protocol.Diarkis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BreakerServer.Services;

public sealed record OutgoingCsms(
    string TargetUserId,
    ushort TargetPlatform,
    uint SubId,
    string Data,
    bool Push,
    TimeSpan Delay = default,
    string? GroupId = null);

public sealed record ConnectionBinding(string Host, int Port, string ConnectionRoomId);

/// <summary>The connection room of a formed match: its ids and the humans in group order (bots are never in it:
/// they are not in the 12105 role list and never attach).</summary>
public sealed record ConnectionGroup(string ConnectionRoomId, string BattleRoomId, IReadOnlyList<string> HumanUserIds);

/// <param name="newBattleRoomId">Test seam: makes a formed match's battleRoomId (default: 16 random hex characters),
/// so a test can replay live bytes that name the room. Not registered in DI, which uses the default.</param>
public sealed class MatchmakingCoordinator(
    IOptions<BreakerOptions> options, ILogger<MatchmakingCoordinator>? logger = null, Func<string>? newBattleRoomId = null)
{
    private static readonly TimeSpan QueueLifetime = TimeSpan.FromMinutes(2);

    // How long the players of a found match have to reach its connection room. Live clients need about 3 s; the game
    // itself gives up after 180 s, with an error (1606).
    private static readonly TimeSpan ConnectDeadline = TimeSpan.FromSeconds(30);

    private sealed class Player(string userId, ushort platform)
    {
        public string UserId { get; } = userId;
        public ushort Platform { get; } = platform;
        public string RoomId { get; set; } = NewId(16);
        public string RoomOwnerId { get; set; } = userId;
        public List<Player> RoomMembers { get; set; } = [];
        public string BattleRoomId { get; } = NewId(16);
        public string SdpData { get; set; } = "{}";
        public JsonObject UserData { get; set; } = [];
        public int DesiredRole { get; set; } = 1;
        public string DesiredStageId { get; set; } = "unselected";
        public bool Completed { get; set; }
        public DateTimeOffset QueuedAt { get; set; }   // when the 12017 arrived
        public MatchGroup? Group { get; set; }
        public bool Connected { get; set; }   // in the connection room of Group, see SetConnected
        public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.UtcNow;
    }

    private sealed class MatchGroup(string battleRoomId, DateTimeOffset formedAt)
    {
        public DateTimeOffset FormedAt { get; } = formedAt;
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string BattleRoomId { get; } = battleRoomId;
        public string ConnectionRoomId { get; } = NewId(16);
        public List<Player> Members { get; } = [];
        public List<JsonObject> Bots { get; } = [];
    }

    private readonly int _matchSize = options.Value.MatchSize;
    private readonly int _minHumans = options.Value.MinHumans;
    private readonly bool _fillWithBots = options.Value.FillWithBots;
    private readonly double _fillAfterSeconds = options.Value.FillAfterSeconds;
    private readonly string _host = options.Value.UdpHost;
    private readonly int _port = options.Value.UdpSessionPort;
    private readonly object _sync = new();
    private readonly Dictionary<string, Player> _players = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _activeBattles = new(StringComparer.Ordinal);
    // battleId -> members in group order and the scores of those whose battle/result arrived. Kept apart from _players: the result
    // screens ask after the host's matching session closed and after each player's battle completed.
    private readonly Dictionary<string, BattleResults> _battleResults = new(StringComparer.Ordinal);
    private static readonly TimeSpan BattleResultsLifetime = TimeSpan.FromHours(1);

    private sealed record BattleResults(DateTimeOffset StartedAt, string[] Members, Dictionary<string, IReadOnlyList<ScoreLine>> Scores);

    public int QueueCount
    {
        get
        {
            lock (_sync)
                return _players.Values.Count(x => x.Group is null && x.Completed);
        }
    }

    public int PlayerCount
    {
        get
        {
            lock (_sync)
                return _players.Count;
        }
    }

    public IReadOnlyList<OutgoingCsms> Handle(CsmsPacket request)
    {
        lock (_sync)
        {
            var inFamily = request.SubId is >= 12000 and <= 12099;
            // Every casual request is answered: a user with no room gets a plain status 0 (never an exception).
            if (inFamily && request.SubId is not (12000 or 12001) && !_players.ContainsKey(request.UserId))
            {
                logger?.LogWarning("Casual request {SubId} from user {UserId} with no room: answered status 0",
                    request.SubId, SensitiveLog.Id(request.UserId));
                return [StatusReply(request)];
            }

            return request.SubId switch
            {
                12000 => Create(request),
                12001 => Join(request),
                12002 => Leave(request),
                12026 => CancelMatching(request),
                12004 => RoomMemberDataGet(request),
                12005 => UpdateMember(request),
                12006 => RoomDataGet(request),
                12008 => RoomOwnerGet(request),
                12011 => Kickout(request),
                12012 => UpdatePreferences(request),
                12017 => Complete(request),
                _ when inFamily => Unhandled(request),
                _ => throw new InvalidDataException($"Unsupported matchmaking sub-ID {request.SubId}.")
            };
        }
    }

    /// <summary>In a party room and in no match group yet (the player may not have sent 12017). The queue keepalive
    /// is pushed to these users; <see cref="IsQueued"/> is the stricter "counted for a match".</summary>
    public bool IsWaiting(string? userId)
    {
        if (userId is null)
            return false;
        lock (_sync)
            return _players.TryGetValue(userId, out var player) && player.Group is null;
    }

    /// <summary>True while the user is still in that match group. The service skips delayed match messages of a
    /// group that dissolved in the meantime.</summary>
    public bool IsInGroup(string userId, string groupId)
    {
        lock (_sync)
            return _players.TryGetValue(userId, out var player) && player.Group?.Id == groupId;
    }

    public bool IsQueued(string? userId)
    {
        if (userId is null)
            return false;
        lock (_sync)
            return _players.TryGetValue(userId, out var player) && player.Group is null && player.Completed;
    }

    /// <summary>True when this coordinator assembled the user's battle (real-player matchmaking).
    /// Practice and bot matches are not tracked here.</summary>
    public bool HasConnectionRoom(string userId)
    {
        lock (_sync)
            return _players.TryGetValue(userId, out var player) && player.Group is not null;
    }

    public bool HasActiveBattle(string userId)
    {
        lock (_sync)
            return _activeBattles.ContainsKey(userId);
    }

    public ConnectionBinding GetConnectionBinding(string userId)
    {
        lock (_sync)
        {
            if (!_players.TryGetValue(userId, out var player) || player.Group is null)
                throw new InvalidDataException("The user has no assembled battle connection room.");
            return new ConnectionBinding(_host, _port, player.Group.ConnectionRoomId);
        }
    }

    /// <summary>The user's match group for the connection room, or null when the user is in no group.</summary>
    public ConnectionGroup? FindConnectionGroup(string userId)
    {
        lock (_sync)
        {
            return _players.TryGetValue(userId, out var player) && player.Group is { } group
                ? new ConnectionGroup(group.ConnectionRoomId, group.BattleRoomId, group.Members.Select(x => x.UserId).ToArray())
                : null;
        }
    }

    /// <summary>The connection room reports who is in it until everyone has joined. Ignored for a match the user is no
    /// longer in: its old connection can close after the next match formed.</summary>
    public void SetConnected(string userId, string connectionRoomId, bool connected)
    {
        lock (_sync)
        {
            if (_players.TryGetValue(userId, out var player) && player.Group?.ConnectionRoomId == connectionRoomId)
                player.Connected = connected;
        }
    }

    /// <summary>battle/start. The live game sends it from the host only (run 20261207-022644), so it starts the battle
    /// for every member: from here on a member who leaves or closes a session does not cancel the match.</summary>
    public string StartBattle(string userId, string leader)
    {
        lock (_sync)
        {
            GetConnectionBinding(userId);
            if (string.IsNullOrWhiteSpace(leader))
                throw new InvalidDataException("A battle leader is required.");
            if (!_activeBattles.TryGetValue(userId, out var battleId))
            {
                battleId = $"{leader}_{DateTimeOffset.Now:yyyyMMddHHmmss}";
                var members = _players[userId].Group!.Members.Select(x => x.UserId).ToArray();
                foreach (var member in members)
                    _activeBattles.TryAdd(member, battleId);

                var now = DateTimeOffset.UtcNow;
                foreach (var old in _battleResults.Where(x => now - x.Value.StartedAt > BattleResultsLifetime).ToArray())
                    _battleResults.Remove(old.Key);
                _battleResults[battleId] = new BattleResults(now, members, new(StringComparer.Ordinal));
            }
            return battleId;
        }
    }

    /// <summary>The user's battle/result arrived. The first one counts. Ignored for an unknown battle or a user who was
    /// not in it.</summary>
    public void ReportBattleResult(string battleId, string userId, IReadOnlyList<ScoreLine> scores)
    {
        lock (_sync)
        {
            if (_battleResults.TryGetValue(battleId, out var battle) && battle.Members.Contains(userId))
                battle.Scores.TryAdd(userId, scores);
        }
    }

    /// <summary>Every member of the battle and their scores, null until their battle/result arrived. Empty for an unknown battle or a
    /// user who was not in it (the ids are login tokens, so only members may see them).</summary>
    public IReadOnlyList<(string UserId, IReadOnlyList<ScoreLine>? Scores)> GetBattleResults(string battleId, string userId)
    {
        lock (_sync)
        {
            return _battleResults.TryGetValue(battleId, out var battle) && battle.Members.Contains(userId)
                ? battle.Members.Select(x => (x, battle.Scores.GetValueOrDefault(x))).ToArray()
                : [];
        }
    }

    public string RequireBattle(string userId)
    {
        lock (_sync)
        {
            return _activeBattles.TryGetValue(userId, out var battleId)
                ? battleId
                : throw new InvalidDataException("The user has no active battle.");
        }
    }

    public void CompleteBattle(string userId)
    {
        lock (_sync)
        {
            RequireBattle(userId);
            _activeBattles.Remove(userId);
            RemovePlayer(userId);
        }
    }

    /// <summary>Drops the user's state (FIN or idle timeout). Before the user's battle starts, the rest of a
    /// formed match goes back to searching (see <see cref="Dissolve"/>). The caller sends the result outside any lock.</summary>
    public IReadOnlyList<OutgoingCsms> RemoveSession(string? userId)
    {
        if (userId is null)
            return [];
        lock (_sync)
        {
            var output = new List<OutgoingCsms>();
            var inBattle = _activeBattles.Remove(userId);
            if (!inBattle && _players.TryGetValue(userId, out var leaver) && leaver.Group is { } group)
                output.AddRange(Dissolve(group, leaver));
            RemovePlayer(userId);
            return output;
        }
    }

    /// <summary>Marks the user's session as alive (any datagram), so a long wait is not expired.</summary>
    public void Touch(string userId, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (_players.TryGetValue(userId, out var player))
                player.LastSeen = now;
        }
    }

    // The group lost `leavers` before its battle started. The others stay in the queue, with their place in it, and get
    // 12123: the game drops the match and its connection and waits for the next 12105 (FUN_140819d80, states 13-15 of
    // FUN_14081ab50). 12116 would not do: the game ignores one about another room (FUN_140803190). The leavers are out of
    // the queue, and so is the rest of their party: it gets the 12116, which takes it back to its room.
    private List<OutgoingCsms> Dissolve(MatchGroup group, params Player[] leavers)
    {
        var output = new List<OutgoingCsms>();
        foreach (var member in group.Members.Where(x => !_activeBattles.ContainsKey(x.UserId)).ToArray())
        {
            group.Members.Remove(member);
            member.Group = null;
            var leaver = leavers.FirstOrDefault(x => x.RoomMembers.Contains(member));
            if (leaver is null)
            {
                output.Add(Push(member, 12123, new { roomId = member.RoomId }));
                continue;
            }
            member.Completed = false;
            if (!leavers.Contains(member))   // the caller answers the leavers
                output.Add(CancelNotice(member, group.BattleRoomId, leaver));
        }
        return output;
    }

    // A player who crashed sends no goodbye, and the others would wait for it until the game gives up. After the deadline
    // the players who are not in the connection room are out; if such a game still runs, its 12116 takes it to its room.
    private List<OutgoingCsms> DropUnconnected(DateTimeOffset now)
    {
        var output = new List<OutgoingCsms>();
        foreach (var group in _players.Values.Select(x => x.Group).OfType<MatchGroup>().Distinct()
                     .Where(x => now - x.FormedAt > ConnectDeadline).ToArray())
        {
            var missing = group.Members.Where(x => !x.Connected && !_activeBattles.ContainsKey(x.UserId)).ToArray();
            if (missing.Length == 0)
                continue;
            logger?.LogWarning("Casual match {BattleRoomId}: {Missing} of {Humans} players did not connect in time; the others search on",
                group.BattleRoomId, missing.Length, group.Members.Count);
            output.AddRange(Dissolve(group, missing));
            output.AddRange(missing.Select(x => CancelNotice(x, group.BattleRoomId, x)));
        }
        return output;
    }

    // 12002: leave room and queue. A formed match dissolves unless the leaver's battle started.
    private IReadOnlyList<OutgoingCsms> Leave(CsmsPacket request)
    {
        var player = Refresh(request);
        var output = new List<OutgoingCsms> { Response(player, 13002, new { status = 0 }) };
        if (!_activeBattles.ContainsKey(player.UserId) && player.Group is { } group)
            output.AddRange(Dissolve(group, player));
        var remaining = player.RoomMembers.Where(x => x != player).ToArray();
        RemovePlayer(player.UserId);
        foreach (var member in remaining)
            output.AddRange(RoomPages(member, member));
        return output;
    }

    // 12026: leave the queue but stay in the party room. In a formed match this dissolves it like a leave.
    // The canceller gets a 12116 too: the game stays on "Connecting..." until it has both 13026 and a 12116 whose
    // cancelPrivateRoomId is its own room (FUN_140812700, FUN_140812570; live 2026-12-07).
    private IReadOnlyList<OutgoingCsms> CancelMatching(CsmsPacket request)
    {
        var player = Refresh(request);
        var output = new List<OutgoingCsms> { Response(player, 13026, new { status = 0 }) };
        var battleRoomId = player.Group?.BattleRoomId ?? player.BattleRoomId;
        if (!_activeBattles.ContainsKey(player.UserId) && player.Group is { } group)
            output.AddRange(Dissolve(group, player));
        if (player.Group is null)
        {
            player.Completed = false;
            output.Add(CancelNotice(player, battleRoomId, player));
        }
        return output;
    }

    // The member list holds {userId} objects (reader FUN_14079f990). A plain id string crashes the game: it parses the
    // digits as JSON and looks up "userId" in a number (live 2026-12-07, access violation in FUN_140362150).
    private static OutgoingCsms CancelNotice(Player target, string battleRoomId, Player canceller) =>
        Push(target, 12116, new
        {
            status = 0,
            battleRoomId,
            cancelPrivateRoomId = canceller.RoomId,
            cancelPrivateRoomMemberList = new[] { new { userId = canceller.UserId } }
        });

    public void Expire(DateTimeOffset now)
    {
        lock (_sync)
        {
            var expired = _players.Values
                .Where(x => x.Group is null && now - x.LastSeen > QueueLifetime)
                .Select(x => x.UserId)
                .ToArray();
            foreach (var userId in expired)
                RemovePlayer(userId);
        }
    }

    // A user who creates or joins a room again has left the match they were in: dissolve it like a leave/FIN
    // and drop the old entry. A battle entry left over from a battle whose battle/result never
    // ran is cleared too (like RemoveSession); a late battle/result then skips CompleteBattle (HasActiveBattle is false).
    // If that battle had started, the old group is not dissolved. Returns the notices for the caller's output.
    private List<OutgoingCsms> DropForRejoin(string userId)
    {
        var notices = new List<OutgoingCsms>();
        var inBattle = _activeBattles.Remove(userId);
        if (_players.TryGetValue(userId, out var old) && old.Group is { } group && !inBattle)
            notices.AddRange(Dissolve(group, old));
        RemovePlayer(userId);
        return notices;
    }

    private IReadOnlyList<OutgoingCsms> Create(CsmsPacket request)
    {
        var player = new Player(request.UserId, request.Platform);
        int gameRule;
        using (var data = JsonDocument.Parse(request.Data))
        {
            player.SdpData = StringProperty(data.RootElement, "sdpData");
            player.UserData = NewUserData(data.RootElement, player);
            gameRule = IntProperty(data.RootElement, "gameRule");
        }

        // Only after the body parsed: a malformed 12000 must not dissolve the group and lose its notices.
        var notices = DropForRejoin(request.UserId);

        player.RoomMembers.Add(player);
        _players.Add(player.UserId, player);
        // The member list follows on the role request.
        var created = new List<OutgoingCsms> { RoomEntered(player, 13000, gameRule) };
        created.AddRange(notices);
        return created;
    }

    // The 13000/13001 body (as in bots mode). The client's 13001 reader (sub_140795BB0) rejects a status 0 without
    // roomId, roomKey and roomData; live, the client then dropped the matching server (error 320422601).
    private static OutgoingCsms RoomEntered(Player player, uint subId, int gameRule) =>
        Response(player, subId, new
        {
            status = 0,
            roomId = player.RoomId,
            roomKey = "0000",
            roomData = new { gameRule },
            rivalBot = 1,
            normalRule = 1,
            coolDown = 1
        });

    // 12001: join someone's party room, or come back to your own. After a match the game rejoins its old room by
    // itself (live run 20261207-022644), and by then that room is gone (the host's matching session closed at battle
    // start) or still holds the finished match. So a room nobody else is in is made anew under the same id.
    // shortcut: joining a friend's room that no longer exists also gives you a room of your own, not an error.
    private IReadOnlyList<OutgoingCsms> Join(CsmsPacket request)
    {
        using var data = JsonDocument.Parse(request.Data);
        var roomId = StringProperty(data.RootElement, "roomId");
        if (roomId.Length == 0)
            throw new InvalidDataException("A room join needs a roomId.");
        var player = new Player(request.UserId, request.Platform)
        {
            RoomId = roomId,
            SdpData = StringProperty(data.RootElement, "sdpData")
        };
        player.UserData = NewUserData(data.RootElement, player);

        // Only after the body parsed, as in Create.
        var notices = DropForRejoin(request.UserId);
        if (_players.Values.FirstOrDefault(x => x.RoomId == roomId) is { } roommate)
        {
            player.RoomOwnerId = roommate.RoomOwnerId;
            player.RoomMembers = roommate.RoomMembers;
        }
        player.RoomMembers.Add(player);
        _players.Add(player.UserId, player);

        var output = new List<OutgoingCsms>();
        foreach (var member in player.RoomMembers)
            output.AddRange(RoomPages(member, player));
        output.Add(RoomEntered(player, 13001, gameRule: 0));   // 12001 carries no gameRule; casual is 0
        output.AddRange(notices);
        return output;
    }

    private IReadOnlyList<OutgoingCsms> UpdateMember(CsmsPacket request)
    {
        var player = RequiredPlayer(request.UserId);
        player.LastSeen = DateTimeOffset.UtcNow;
        using var data = JsonDocument.Parse(request.Data);
        if (data.RootElement.TryGetProperty("sdpData", out _))
            player.SdpData = StringProperty(data.RootElement, "sdpData");
        if (data.RootElement.TryGetProperty("userData", out var userData) && userData.ValueKind == JsonValueKind.Object)
        {
            // Merge: the client's userData may omit desiredRole/desiredStageId, which 12012 set.
            foreach (var item in JsonNode.Parse(userData.GetRawText())!.AsObject())
                player.UserData[item.Key] = item.Value?.DeepClone();
        }

        var output = new List<OutgoingCsms> { Response(player, 13005, new { status = 0 }) };
        output.AddRange(RoomPages(player, player));
        output.Add(Push(player, 12120, new { roomId = player.RoomId }));
        return output;
    }

    private IReadOnlyList<OutgoingCsms> UpdatePreferences(CsmsPacket request)
    {
        var player = RequiredPlayer(request.UserId);
        player.LastSeen = DateTimeOffset.UtcNow;
        using var data = JsonDocument.Parse(request.Data);
        player.DesiredRole = IntProperty(data.RootElement, "desiredRole");
        var stage = StringProperty(data.RootElement, "desiredStageId");
        player.DesiredStageId = stage.Length == 0 ? "unselected" : stage;
        player.UserData["desiredRole"] = player.DesiredRole;
        player.UserData["desiredStageId"] = player.DesiredStageId;

        var output = new List<OutgoingCsms> { Response(player, 13012, new { status = 0 }) };
        output.AddRange(RoomPages(player, player));
        return output;
    }

    private IReadOnlyList<OutgoingCsms> Complete(CsmsPacket request)
    {
        var player = RequiredPlayer(request.UserId);
        player.LastSeen = DateTimeOffset.UtcNow;
        if (!player.Completed)
            player.QueuedAt = player.LastSeen;
        player.Completed = true;
        // 13017, 12118, then the search screen: 12102 lists only this player's party (as in bots mode).
        var output = new List<OutgoingCsms>
        {
            Response(player, 13017, new { status = 0, battleRoomId = player.BattleRoomId }),
            Push(player, 12118, new { roomId = player.RoomId })
        };
        // A repeated 12017 from a player already in a group gets no party-only search pages.
        if (player.Group is null)
            output.AddRange(Pages(player, 12102, new JsonObject { ["battleRoomId"] = player.BattleRoomId },
                player.UserId, player.RoomMembers.Select(Member).ToArray()));

        output.AddRange(FormMatches(DateTimeOffset.UtcNow));
        return output;
    }

    /// <summary>Ends found matches whose players did not all connect in time, then forms the matches the queue and the
    /// fill timer allow. Returns the messages; the caller sends them outside any lock.</summary>
    public IReadOnlyList<OutgoingCsms> Tick(DateTimeOffset now)
    {
        lock (_sync)
            return [.. DropUnconnected(now), .. FormMatches(now)];
    }

    // The one place that decides when a match forms. Queue = players who sent 12017 and are in no group,
    // oldest first. 1) MatchSize humans: a full match. 2) FillWithBots, MinHumans reached and the oldest has
    // waited FillAfterSeconds: the whole queue plus bots. 3) Otherwise wait.
    private List<OutgoingCsms> FormMatches(DateTimeOffset now)
    {
        var output = new List<OutgoingCsms>();
        while (true)
        {
            var queue = _players.Values.Where(x => x.Group is null && x.Completed)
                .OrderBy(x => x.QueuedAt).ToList();
            List<Player> humans;
            if (queue.Count >= _matchSize)
                humans = queue.GetRange(0, _matchSize);
            else if (_fillWithBots && queue.Count >= _minHumans && queue.Count > 0
                     && (now - queue[0].QueuedAt).TotalSeconds >= _fillAfterSeconds)
                humans = queue;
            else
                return output;

            var group = new MatchGroup(newBattleRoomId?.Invoke() ?? NewId(16), now);
            foreach (var member in humans)
            {
                member.Group = group;
                member.Connected = false;
            }
            group.Members.AddRange(humans);
            for (var i = 1; i <= _matchSize - humans.Count; i++)
                group.Bots.Add(BotMember(i));
            output.AddRange(MatchFound(group));
        }
    }

    // Bots-mode member layout (TrialBots(casual: true)): user id BOT{i:D29}, casual role 11 (Survivor).
    private static JsonObject BotMember(int index)
    {
        var userId = $"BOT{index:D29}";
        var name = $"BOT {index}";
        var sdp = new JsonObject
        {
            ["player_level"] = 1,
            ["p2p_room_id"] = string.Empty,
            ["p2p_uid"] = userId,
            ["platform"] = 3,
            ["pf_uid"] = "0",
            ["patroller_name"] = "SURVIVOR",
            ["account_name"] = name,
            ["able_rematch"] = true,
            ["prac_update"] = false,
        };
        return new JsonObject
        {
            ["userId"] = userId,
            ["userData"] = new JsonObject
            {
                ["userName"] = name,
                ["userRank"] = 1,
                ["userRivalRank"] = 1,
                ["desiredRole"] = 11,
                ["desiredStageId"] = "unselected",
                ["platform"] = 3,
            },
            ["sdpData"] = sdp.ToJsonString(),
        };
    }

    // Casual roles: 10 = Raider, 11 = Survivor. Exactly one Raider per match (the client fails with 320001603
    // otherwise) and the Raider hosts: the first-queued human asking for Raider (desiredRole 0 mod 10), else the
    // first-queued human (a role list needs a Raider and bots are not in it; revisit in B5/D2).
    private static Player PickHost(MatchGroup group) =>
        group.Members.FirstOrDefault(x => x.DesiredRole % 10 == 0) ?? group.Members[0];

    // Live sequence per member: 12102 roster pages, then 12105 after 1.5 s, then 12119 1 s later. The delay sits
    // on the first message of each step (Delay counts from the previous message in the list). Bots are in the
    // 12102 roster only, never in the 12105 role list.
    private IReadOnlyList<OutgoingCsms> MatchFound(MatchGroup group)
    {
        var host = PickHost(group);
        logger?.LogInformation("Casual match {BattleRoomId}: host {HostUserId}, humans {Humans}, bots {Bots}",
            group.BattleRoomId, SensitiveLog.Id(host.UserId), group.Members.Count, group.Bots.Count);
        var stage = host.DesiredStageId is "unselected" or "" ? "1000" : host.DesiredStageId;
        var roles = group.Members.Select(x => new { userId = x.UserId, role = x == host ? 10 : 11 }).ToArray();
        var roster = group.Members.Select(Member)
            .Concat(group.Bots.Select(x => (JsonObject)x.DeepClone())).ToArray();

        var output = new List<OutgoingCsms>();
        foreach (var target in group.Members)
            output.AddRange(Pages(target, 12102, new JsonObject { ["battleRoomId"] = group.BattleRoomId },
                host.UserId, roster));

        for (var i = 0; i < group.Members.Count; i++)
            output.Add(Push(group.Members[i], 12105, new
            {
                roleList = roles,
                battleRoomId = group.BattleRoomId,
                stageId = stage,
                rivalPriorityPoint = 0,
                patrollerPriorityPoint = 0
            }) with { Delay = i == 0 ? TimeSpan.FromSeconds(1.5) : default });

        for (var i = 0; i < group.Members.Count; i++)
            output.Add(Push(group.Members[i], 12119, new
            {
                connectionRoomId = group.ConnectionRoomId,
                serverIp = _host,
                serverPort = _port
            }) with { Delay = i == 0 ? TimeSpan.FromSeconds(1) : default });

        return output.Select(x => x with { GroupId = group.Id }).ToList();
    }

    private IReadOnlyList<OutgoingCsms> RoomMemberDataGet(CsmsPacket request)
    {
        var player = Refresh(request);
        var output = new List<OutgoingCsms> { Response(player, 13004, new { status = 0 }) };
        output.AddRange(RoomPages(player, player));
        return output;
    }

    private IReadOnlyList<OutgoingCsms> RoomDataGet(CsmsPacket request) =>
        [Response(Refresh(request), 13006, new { status = 0, roomData = new { gameRule = 0 } })];

    private IReadOnlyList<OutgoingCsms> RoomOwnerGet(CsmsPacket request)
    {
        var player = Refresh(request);
        return [Response(player, 13008, new { status = 0, roomId = player.RoomId, roomOwnerUserId = player.RoomOwnerId })];
    }

    // Party kick is out of scope: answered, nothing changes.
    private IReadOnlyList<OutgoingCsms> Kickout(CsmsPacket request)
    {
        logger?.LogInformation("Casual players: 12011 kickout from {UserId} ignored", SensitiveLog.Id(request.UserId));
        return [Response(Refresh(request), 13011, new { status = 0 })];
    }

    private IReadOnlyList<OutgoingCsms> Unhandled(CsmsPacket request)
    {
        logger?.LogWarning("Casual players: unhandled request {SubId}", request.SubId);
        return [Response(Refresh(request), request.SubId + 1000, new { status = 0 })];
    }

    private Player Refresh(CsmsPacket request)
    {
        var player = RequiredPlayer(request.UserId);
        player.LastSeen = DateTimeOffset.UtcNow;
        return player;
    }

    private static OutgoingCsms StatusReply(CsmsPacket request) =>
        new(request.UserId, request.Platform, request.SubId + 1000, "{\"status\":0}", Push: false);

    // The member list of `source`'s room, sent to `target`: one member per message, total = number of
    // messages, serial = this message (1-based). One 8-member message dropped the live client (330000104).
    private static List<OutgoingCsms> RoomPages(Player target, Player source) =>
        Pages(target, 12101, new JsonObject { ["roomId"] = source.RoomId }, source.RoomOwnerId,
            source.RoomMembers.Select(Member).ToArray());

    private static List<OutgoingCsms> Pages(
        Player target, uint subId, JsonObject key, string ownerUserId, IReadOnlyList<JsonObject> members)
    {
        var output = new List<OutgoingCsms>();
        var snapshot = members.ToArray();
        for (var page = 0; page < snapshot.Length; page++)
        {
            var body = (JsonObject)key.DeepClone();
            body["roomOwnerUserId"] = ownerUserId;
            body["roomMemberList"] = new JsonArray(snapshot[page].DeepClone());
            body["total"] = snapshot.Length;
            body["serial"] = page + 1;
            output.Add(new OutgoingCsms(target.UserId, target.Platform, subId, body.ToJsonString(), Push: true));
        }
        return output;
    }

    private static JsonObject NewUserData(JsonElement data, Player player) => new()
    {
        ["userName"] = StringProperty(data, "userName"),
        ["userRank"] = IntProperty(data, "userRank"),
        ["userRivalRank"] = IntProperty(data, "userRivalRank"),
        ["desiredRole"] = player.DesiredRole,
        ["desiredStageId"] = player.DesiredStageId,
        ["platform"] = 3
    };

    private static JsonObject Member(Player player) => new()
    {
        ["userId"] = player.UserId,
        ["userData"] = player.UserData.DeepClone(),
        ["sdpData"] = player.SdpData
    };

    private static OutgoingCsms Response(Player player, uint subId, object data) =>
        new(player.UserId, player.Platform, subId, JsonSerializer.Serialize(data), Push: false);

    private static OutgoingCsms Push(Player player, uint subId, object data) =>
        new(player.UserId, player.Platform, subId, JsonSerializer.Serialize(data), Push: true);

    private Player RequiredPlayer(string userId) =>
        _players.TryGetValue(userId, out var player)
            ? player
            : throw new InvalidDataException("Create a matchmaking room before using this sub-ID.");

    private void RemovePlayer(string userId)
    {
        if (!_players.Remove(userId, out var player))
            return;
        player.RoomMembers.Remove(player);
        player.Group?.Members.Remove(player);
        // The party's owner left: the first remaining member owns the room (every member holds its own copy).
        if (player.RoomOwnerId == player.UserId && player.RoomMembers.Count > 0)
        {
            var owner = player.RoomMembers[0].UserId;
            foreach (var member in player.RoomMembers)
                member.RoomOwnerId = owner;
        }
    }

    private static string StringProperty(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.GetRawText()
            : string.Empty;

    private static int IntProperty(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : 0;

    private static string NewId(int length) => Guid.NewGuid().ToString("N")[..length];
}
