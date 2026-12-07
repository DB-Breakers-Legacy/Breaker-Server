using System.Text.Json;
using BreakerServer.Configuration;
using BreakerServer.Protocol.Diarkis;
using BreakerServer.Services;
using Microsoft.Extensions.Options;
using Xunit;

namespace BreakerServer.ProtocolTests;

public sealed class MatchmakingCoordinatorTests
{
    [Fact]
    public void EightPlayersProduceRolesFinalRostersAndOneConnectionBinding()
    {
        var coordinator = CreateCoordinator();
        IReadOnlyList<OutgoingCsms> final = [];
        for (var index = 1; index <= 8; index++)
        {
            var userId = UserId(index);
            var created = coordinator.Handle(Request(userId, 12000, CreateData(index)));
            Assert.Equal([13000U], created.Select(x => x.SubId).ToArray());
            Assert.False(created[0].Push);
            var roomId = Property(created[0].Data, "roomId").GetString()!;

            coordinator.Handle(Request(userId, 12012, index == 1
                ? "{\"desiredRole\":20,\"desiredStageId\":\"1000\"}"
                : "{\"desiredRole\":11,\"desiredStageId\":\"unselected\"}"));
            coordinator.Handle(Request(userId, 12005,
                JsonSerializer.Serialize(new { roomId, sdpData = SdpData(index) })));
            final = coordinator.Handle(Request(userId, 12017,
                JsonSerializer.Serialize(new { roomId })));
        }

        var finalList = final.ToList();
        var roleMessages = final.Where(x => x.SubId == 12105).ToArray();
        var bindingMessages = final.Where(x => x.SubId == 12119).ToArray();
        Assert.Equal(8, roleMessages.Length);
        Assert.Equal(8, bindingMessages.Length);
        Assert.True(finalList.FindIndex(x => x.SubId == 13017) <
                    finalList.FindIndex(x => x.SubId == 12105));

        // Live rules: 10 = Raider (honoured desiredRole), 11 = Survivor; 12105 after 1.5 s, 12119 1 s later.
        var roleList = Property(roleMessages[0].Data, "roleList").EnumerateArray().ToArray();
        Assert.Equal(8, roleList.Length);
        Assert.Equal(1, roleList.Count(x => x.GetProperty("role").GetInt32() == 10));
        Assert.Equal(7, roleList.Count(x => x.GetProperty("role").GetInt32() == 11));
        Assert.Equal(10, roleList.Single(x => x.GetProperty("userId").GetString() == UserId(1)).GetProperty("role").GetInt32());
        Assert.Equal("1000", Property(roleMessages[0].Data, "stageId").GetString());
        Assert.Equal(TimeSpan.FromSeconds(1.5), roleMessages[0].Delay);
        Assert.All(roleMessages.Skip(1), x => Assert.Equal(TimeSpan.Zero, x.Delay));
        Assert.Equal(TimeSpan.FromSeconds(1), bindingMessages[0].Delay);
        Assert.Single(roleMessages.Select(x => Property(x.Data, "battleRoomId").GetString()).Distinct());

        // Formation 12102: before 12105, one member per message, total = 8 pages per target.
        var formation = finalList.Take(finalList.FindIndex(x => x.SubId == 12105))
            .Where(x => x.SubId == 12102 && Property(x.Data, "total").GetInt32() == 8).ToArray();
        Assert.Equal(64, formation.Length);
        foreach (var page in formation)
        {
            Assert.Equal(1, Property(page.Data, "roomMemberList").GetArrayLength());
            Assert.Equal(UserId(1), Property(page.Data, "roomOwnerUserId").GetString());
            Assert.Equal(18, page.TargetUserId.Length);
        }
        Assert.Equal(8, formation.Select(x => x.TargetUserId).Distinct().Count());
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8],
            formation.Where(x => x.TargetUserId == UserId(2)).Select(x => Property(x.Data, "serial").GetInt32()).ToArray());

        var sample = formation[0];
        var push = CsmsCodec.BuildResponse(
            sample.TargetUserId, sample.TargetPlatform, sample.SubId, sample.Data, push: true);
        Assert.Single(Fragmentation.Split(9, push, 1300));   // one page fits one datagram

        var bindings = Enumerable.Range(1, 8)
            .Select(index => coordinator.GetConnectionBinding(UserId(index)))
            .ToArray();
        Assert.Single(bindings.Select(x => x.ConnectionRoomId).Distinct());
        Assert.All(bindings, x => Assert.Equal("127.0.0.1", x.Host));
        Assert.All(bindings, x => Assert.Equal(7102, x.Port));
        Assert.Equal(0, coordinator.QueueCount);
    }

    [Fact]
    public void InviteJoinSharesRoomAndDisconnectShrinksRoster()
    {
        var coordinator = CreateCoordinator();
        var ownerId = UserId(1);
        var guestId = UserId(2);
        var created = coordinator.Handle(Request(ownerId, 12000, CreateData(1)));
        var roomId = Property(created[0].Data, "roomId").GetString()!;
        var joinData = JsonSerializer.Serialize(new
        {
            roomId,
            userName = "Player2",
            userRank = 2,
            userRivalRank = 3,
            sdpData = SdpData(2)
        });

        var joined = coordinator.Handle(Request(guestId, 12001, joinData));
        // One member per message: 2 members x 2 messages (each member gets the whole list).
        Assert.Equal(4, joined.Count(x => x.SubId == 12101));
        Assert.Equal(13001U, joined.Last().SubId);
        Assert.Equal(2, Property(joined[0].Data, "total").GetInt32());
        Assert.Equal(1, Property(joined[0].Data, "serial").GetInt32());
        Assert.Equal(2, Property(joined[1].Data, "serial").GetInt32());
        Assert.Equal(ownerId, Property(joined[0].Data, "roomOwnerUserId").GetString());
        Assert.Equal(1, Property(joined[0].Data, "roomMemberList").GetArrayLength());
        Assert.Equal(JsonValueKind.Object, Property(joined[0].Data, "roomMemberList")[0].GetProperty("userData").ValueKind);

        coordinator.Handle(Request(guestId, 12001, joinData));
        Assert.Equal(2, coordinator.PlayerCount);
        coordinator.RemoveSession(guestId);
        var ownerUpdate = coordinator.Handle(Request(ownerId, 12005, "{\"sdpData\":\"{}\"}"));
        var ownerPage = ownerUpdate.First(x => x.SubId == 12101);
        Assert.Equal(1, Property(ownerPage.Data, "total").GetInt32());
        Assert.Equal([13005U, 12101U, 12120U], ownerUpdate.Select(x => x.SubId).ToArray());   // 12120 after 13005
    }

    [Fact]
    public void DuplicateJoinTimeoutDisconnectAndRequeueDoNotLeaveStalePlayers()
    {
        var coordinator = CreateCoordinator();
        var userId = UserId(1);
        var first = coordinator.Handle(Request(userId, 12000, CreateData(1)));
        var firstRoom = Property(first[0].Data, "roomId").GetString();
        Assert.Equal(1, coordinator.PlayerCount);

        var duplicate = coordinator.Handle(Request(userId, 12000, CreateData(1)));
        var duplicateRoom = Property(duplicate[0].Data, "roomId").GetString();
        Assert.NotEqual(firstRoom, duplicateRoom);
        Assert.Equal(1, coordinator.PlayerCount);

        coordinator.Expire(DateTimeOffset.UtcNow.AddMinutes(3));
        Assert.Equal(0, coordinator.PlayerCount);
        Assert.Equal(0, coordinator.QueueCount);
        Assert.Throws<InvalidDataException>(() => coordinator.GetConnectionBinding(userId));

        coordinator.Handle(Request(userId, 12000, CreateData(1)));
        coordinator.RemoveSession(userId);
        Assert.Equal(0, coordinator.PlayerCount);

        coordinator.Handle(Request(userId, 12000, CreateData(1)));
        Assert.Equal(1, coordinator.PlayerCount);
        Assert.False(coordinator.IsQueued(userId));   // in a room, but 12017 not sent yet
    }

    [Fact]
    public void MatchFormsWhenMatchSizeHumansQueue()
    {
        var coordinator = CreateCoordinator(o => o.MatchSize = 2);
        var first = Queue(coordinator, 1);
        var second = Queue(coordinator, 2);

        Assert.DoesNotContain(first, x => x.SubId == 12105);
        var roles = second.Where(x => x.SubId == 12105).Select(x => x.TargetUserId).OrderBy(x => x).ToArray();
        Assert.Equal([UserId(1), UserId(2)], roles);
    }

    [Fact]
    public void FillWithBotsFormsAfterFillAfterSeconds()
    {
        var coordinator = CreateCoordinator(o =>
        {
            o.MatchSize = 8;
            o.MinHumans = 2;
            o.FillWithBots = true;
            o.FillAfterSeconds = 30;
        });
        Queue(coordinator, 1);
        Queue(coordinator, 2);
        var now = DateTimeOffset.UtcNow;

        Assert.Empty(coordinator.Tick(now.AddSeconds(29)));
        var formed = coordinator.Tick(now.AddSeconds(31));

        Assert.Equal([UserId(1), UserId(2)],
            formed.Where(x => x.SubId == 12105).Select(x => x.TargetUserId).OrderBy(x => x).ToArray());
        var ids = formed.Where(x => x.SubId == 12102 && x.TargetUserId == UserId(1))
            .SelectMany(x => Property(x.Data, "roomMemberList").EnumerateArray())
            .Select(x => x.GetProperty("userId").GetString()!)
            .Distinct().ToArray();
        Assert.Equal(8, ids.Length);
        Assert.Equal(6, ids.Count(x => x.StartsWith("BOT", StringComparison.Ordinal)));
        Assert.Equal(0, coordinator.QueueCount);
        Assert.Empty(coordinator.Tick(now.AddSeconds(60)));
    }

    [Fact]
    public void BotFilledMatch_KeepsBotsOutOfTheRoleListAndPagesTheRoster()
    {
        var coordinator = CreateCoordinator(o =>
        {
            o.MatchSize = 8;
            o.MinHumans = 2;
            o.FillWithBots = true;
            o.FillAfterSeconds = 30;
        });
        Queue(coordinator, 1);
        Queue(coordinator, 2);
        var formed = coordinator.Tick(DateTimeOffset.UtcNow.AddSeconds(31));

        foreach (var found in formed.Where(x => x.SubId == 12105))
        {
            var ids = Property(found.Data, "roleList").EnumerateArray().Select(x => x.GetProperty("userId").GetString()).OrderBy(x => x).ToArray();
            Assert.Equal([UserId(1), UserId(2)], ids!);
        }
        var pages = formed.Where(x => x.SubId == 12102 && x.TargetUserId == UserId(1)).ToArray();
        Assert.Equal(8, pages.Length);
        Assert.All(pages, p =>
        {
            Assert.Equal(8, Property(p.Data, "total").GetInt32());
            Assert.Equal(1, Property(p.Data, "roomMemberList").GetArrayLength());
        });
        Assert.Equal(6, pages.Count(p => Property(p.Data, "roomMemberList")[0].GetProperty("userId").GetString()!.StartsWith("BOT", StringComparison.Ordinal)));
    }

    [Fact]
    public void NoFillWhenBotsOff()
    {
        var coordinator = CreateCoordinator(o => { o.MatchSize = 8; o.FillWithBots = false; });
        Queue(coordinator, 1);
        Queue(coordinator, 2);

        Assert.Empty(coordinator.Tick(DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Equal(2, coordinator.QueueCount);
    }

    [Fact]
    public void MinHumansBlocksFill()
    {
        var coordinator = CreateCoordinator(o => { o.MinHumans = 3; o.FillWithBots = true; o.FillAfterSeconds = 0; });
        Queue(coordinator, 1);
        Queue(coordinator, 2);

        Assert.Empty(coordinator.Tick(DateTimeOffset.UtcNow.AddMinutes(1)));
    }

    [Theory]
    [InlineData(new[] { 10, 10 }, 0)]
    [InlineData(new[] { 11, 11 }, 0)]
    [InlineData(new[] { 11, 10 }, 1)]
    [InlineData(new[] { 10, 11, 11, 10 }, 0)]
    public void RoleList_HasExactlyOneRaider(int[] desiredRoles, int raiderIndex)
    {
        var coordinator = CreateCoordinator(o => o.MatchSize = desiredRoles.Length);
        IReadOnlyList<OutgoingCsms> last = [];
        for (var i = 0; i < desiredRoles.Length; i++)
        {
            var userId = UserId(i + 1);
            var created = coordinator.Handle(Request(userId, 12000, CreateData(i + 1)));
            var roomId = Property(created[0].Data, "roomId").GetString()!;
            coordinator.Handle(Request(userId, 12012, JsonSerializer.Serialize(
                new { desiredRole = desiredRoles[i], desiredStageId = "unselected" })));
            last = coordinator.Handle(Request(userId, 12017, JsonSerializer.Serialize(new { roomId })));
        }

        var host = UserId(raiderIndex + 1);
        var found = last.Where(x => x.SubId == 12105).ToArray();
        Assert.Equal(desiredRoles.Length, found.Length);
        Assert.Single(found.Select(x => Property(x.Data, "roleList").ToString()).Distinct());
        var roles = Property(found[0].Data, "roleList").EnumerateArray().ToArray();
        Assert.Equal(desiredRoles.Length, roles.Length);
        var raiders = roles.Where(r => r.GetProperty("role").GetInt32() == 10).ToArray();
        Assert.Equal(host, Assert.Single(raiders).GetProperty("userId").GetString()!);
        Assert.Equal(desiredRoles.Length - 1, roles.Count(r => r.GetProperty("role").GetInt32() == 11));
        // Match-found roster pages (total = all members); the last player's own search-screen 12102 has total 1.
        var roster = last.Where(x => x.SubId == 12102 && Property(x.Data, "total").GetInt32() == desiredRoles.Length).ToArray();
        Assert.Equal(desiredRoles.Length * desiredRoles.Length, roster.Length);
        foreach (var page in roster)
            Assert.Equal(host, Property(page.Data, "roomOwnerUserId").GetString()!);
    }

    private static IReadOnlyList<OutgoingCsms> Queue(MatchmakingCoordinator coordinator, int index)
    {
        var userId = UserId(index);
        var created = coordinator.Handle(Request(userId, 12000, CreateData(index)));
        var roomId = Property(created[0].Data, "roomId").GetString()!;
        return coordinator.Handle(Request(userId, 12017, JsonSerializer.Serialize(new { roomId })));
    }

    [Fact]
    public void MemberDataSet_MergesUserData_KeepsDesiredRole()
    {
        var coordinator = CreateCoordinator();
        var userId = UserId(1);
        coordinator.Handle(Request(userId, 12000, CreateData(1)));
        coordinator.Handle(Request(userId, 12012, "{\"desiredRole\":11,\"desiredStageId\":\"1000\"}"));
        coordinator.Handle(Request(userId, 12005, "{\"userData\":{\"userName\":\"Renamed\"}}"));

        var page = coordinator.Handle(Request(userId, 12004, "{}")).First(x => x.SubId == 12101);
        var userData = Property(page.Data, "roomMemberList")[0].GetProperty("userData");
        Assert.Equal(11, userData.GetProperty("desiredRole").GetInt32());
        Assert.Equal("1000", userData.GetProperty("desiredStageId").GetString());
        Assert.Equal("Renamed", userData.GetProperty("userName").GetString());
    }

    [Fact]
    public void RequestFromUserWithNoRoom_GetsStatusZeroReply()
    {
        var coordinator = CreateCoordinator();
        foreach (var id in new uint[] { 12004, 12005, 12006, 12008, 12012, 12017 })
        {
            var reply = Assert.Single(coordinator.Handle(Request(UserId(9), id, "{}")));
            Assert.Equal(id + 1000, reply.SubId);
            Assert.Equal(UserId(9), reply.TargetUserId);
            Assert.False(reply.Push);
            Assert.Equal(0, Property(reply.Data, "status").GetInt32());
        }
        Assert.Equal(0, coordinator.PlayerCount);
    }

    [Fact]
    public void QueuedPlayerWithLiveSession_IsNotExpired()
    {
        var coordinator = CreateCoordinator(o => o.MatchSize = 8);
        Queue(coordinator, 1);
        var now = DateTimeOffset.UtcNow;

        coordinator.Touch(UserId(1), now.AddSeconds(110));
        coordinator.Expire(now.AddSeconds(180));
        Assert.True(coordinator.IsQueued(UserId(1)));

        coordinator.Expire(now.AddSeconds(400));
        Assert.False(coordinator.IsQueued(UserId(1)));
        Assert.Equal(0, coordinator.PlayerCount);
    }

    [Fact]
    public void LeaveAfterMatchFound_NotifiesTheOthers()
    {
        var coordinator = CreateCoordinator(o => o.MatchSize = 2);
        Queue(coordinator, 1);
        var found = Queue(coordinator, 2);
        var battleRoomId = Property(
            found.Last(x => x.SubId == 12102 && x.TargetUserId == UserId(2)).Data, "battleRoomId").GetString();
        Assert.True(coordinator.HasConnectionRoom(UserId(2)));

        var notices = coordinator.RemoveSession(UserId(1));

        var notice = Assert.Single(notices);
        Assert.Equal(12116U, notice.SubId);
        Assert.True(notice.Push);
        Assert.Equal(UserId(2), notice.TargetUserId);
        Assert.Equal(0, Property(notice.Data, "status").GetInt32());
        Assert.Equal(battleRoomId, Property(notice.Data, "battleRoomId").GetString());
        Assert.Equal([UserId(1)],
            Property(notice.Data, "cancelPrivateRoomMemberList").EnumerateArray().Select(x => x.GetProperty("userId").GetString()).ToArray());
        Assert.False(string.IsNullOrEmpty(Property(notice.Data, "cancelPrivateRoomId").GetString()));
        Assert.False(coordinator.HasConnectionRoom(UserId(2)));
        Assert.False(coordinator.IsQueued(UserId(2)));
        Assert.Equal(0, coordinator.QueueCount);
        Assert.Equal(1, coordinator.PlayerCount);
    }

    [Fact]
    public void RecreateAfterMatchFound_NotifiesTheOthers()
    {
        var coordinator = CreateCoordinator(o => o.MatchSize = 2);
        Queue(coordinator, 1);
        Queue(coordinator, 2);
        Assert.True(coordinator.HasConnectionRoom(UserId(2)));

        var output = coordinator.Handle(Request(UserId(1), 12000, CreateData(1)));

        Assert.Contains(output, x => x.SubId == 13000 && x.TargetUserId == UserId(1));
        var notice = Assert.Single(output, x => x.SubId == 12116);
        Assert.Equal(UserId(2), notice.TargetUserId);
        Assert.Equal([UserId(1)],
            Property(notice.Data, "cancelPrivateRoomMemberList").EnumerateArray().Select(x => x.GetProperty("userId").GetString()).ToArray());
        Assert.False(coordinator.HasConnectionRoom(UserId(2)));
        Assert.False(coordinator.IsQueued(UserId(2)));
        Assert.Equal(2, coordinator.PlayerCount);
    }

    [Fact]
    public void RequeueAfterDissolve_FormsANewMatchWithFreshIds()
    {
        var coordinator = CreateCoordinator(o => o.MatchSize = 2);
        Queue(coordinator, 1);
        var first = Queue(coordinator, 2);
        var oldGroup = first.First(x => x.SubId == 12105).GroupId!;
        var oldBattle = Property(first.First(x => x.SubId == 12105).Data, "battleRoomId").GetString();
        Assert.True(coordinator.IsInGroup(UserId(2), oldGroup));

        coordinator.RemoveSession(UserId(1));
        Assert.False(coordinator.IsInGroup(UserId(2), oldGroup));

        Queue(coordinator, 1);
        var second = Queue(coordinator, 2);
        var found = second.First(x => x.SubId == 12105);
        Assert.NotEqual(oldGroup, found.GroupId);
        Assert.NotEqual(oldBattle, Property(found.Data, "battleRoomId").GetString());
        Assert.True(coordinator.IsInGroup(UserId(2), found.GroupId!));
    }

    [Fact]
    public void LeaveAfterBattleStart_RemovesTheLeaverWithoutNotice()
    {
        var coordinator = CreateCoordinator(o => o.MatchSize = 2);
        Queue(coordinator, 1);
        Queue(coordinator, 2);
        coordinator.StartBattle(UserId(1), UserId(1));

        Assert.Empty(coordinator.RemoveSession(UserId(1)));
        Assert.True(coordinator.HasConnectionRoom(UserId(2)));
        Assert.Equal(1, coordinator.PlayerCount);
    }

    [Fact]
    public void RequeueAfterUnfinishedBattle_ClearsTheBattleEntry()
    {
        var coordinator = CreateCoordinator(o => o.MatchSize = 2);
        Queue(coordinator, 1);
        Queue(coordinator, 2);
        coordinator.StartBattle(UserId(1), UserId(1));
        coordinator.StartBattle(UserId(2), UserId(1));
        Assert.True(coordinator.HasActiveBattle(UserId(1)));

        // Player 1 requeues without battle/result ever running.
        Queue(coordinator, 1);
        Assert.False(coordinator.HasActiveBattle(UserId(1)));

        // Player 1 matches player 3; player 3 leaves before battle/start: player 1 must get 12116.
        var found = Queue(coordinator, 3);
        Assert.Contains(found, x => x.SubId == 12105);
        var notices = coordinator.RemoveSession(UserId(3));

        var notice = Assert.Single(notices, x => x.SubId == 12116);
        Assert.Equal(UserId(1), notice.TargetUserId);
    }

    [Fact]
    public void LateBattleResultAfterRequeue_KeepsTheNewQueueEntry()
    {
        var coordinator = CreateCoordinator(o => o.MatchSize = 2);
        Queue(coordinator, 1);
        Queue(coordinator, 2);
        coordinator.StartBattle(UserId(1), UserId(1));
        coordinator.StartBattle(UserId(2), UserId(1));

        Queue(coordinator, 1);

        // The API only calls CompleteBattle when HasActiveBattle is true.
        Assert.False(coordinator.HasActiveBattle(UserId(1)));
        Assert.True(coordinator.IsQueued(UserId(1)));
    }

    [Fact]
    public void RoomLeave_TellsPartyMembersAndRemovesTheLeaver()
    {
        var coordinator = CreateCoordinator();
        var created = coordinator.Handle(Request(UserId(1), 12000, CreateData(1)));
        var roomId = Property(created[0].Data, "roomId").GetString();
        coordinator.Handle(Request(UserId(2), 12001, JsonSerializer.Serialize(new
        {
            roomId, userName = "Player2", userRank = 2, userRivalRank = 3, sdpData = SdpData(2)
        })));

        var output = coordinator.Handle(Request(UserId(2), 12002, "{}"));

        Assert.Equal(13002U, output[0].SubId);
        Assert.Equal(UserId(2), output[0].TargetUserId);
        var pages = output.Where(x => x.SubId == 12101).ToArray();
        Assert.Single(pages);
        Assert.Equal(UserId(1), pages[0].TargetUserId);
        Assert.Equal(1, Property(pages[0].Data, "total").GetInt32());
        Assert.Equal(1, coordinator.PlayerCount);
    }

    [Fact]
    public void RequeueAfterCancel_LeavesOnePlayer()
    {
        var coordinator = CreateCoordinator();
        var userId = UserId(1);
        var created = coordinator.Handle(Request(userId, 12000, CreateData(1)));
        var roomId = Property(created[0].Data, "roomId").GetString();
        coordinator.Handle(Request(userId, 12017, JsonSerializer.Serialize(new { roomId })));
        Assert.Equal(1, coordinator.QueueCount);

        var cancel = coordinator.Handle(Request(userId, 12026, "{}"));
        Assert.Equal([13026U, 12116U], cancel.Select(x => x.SubId));
        Assert.Equal(1, coordinator.PlayerCount);   // stays in the party room, but is not counted for a match
        created = coordinator.Handle(Request(userId, 12000, CreateData(1)));
        roomId = Property(created[0].Data, "roomId").GetString();
        coordinator.Handle(Request(userId, 12017, JsonSerializer.Serialize(new { roomId })));

        Assert.Equal(1, coordinator.PlayerCount);
        Assert.Equal(1, coordinator.QueueCount);
    }

    [Fact]
    public void CancelMatching_TellsTheCancellerItsOwnRoomWasCancelled()
    {
        // The game stays on "Connecting..." until it has 13026 and a 12116 whose cancelPrivateRoomId is its own room
        // (FUN_140812700 / FUN_140812570; live 2026-12-07: stuck with 13026 alone).
        var coordinator = CreateCoordinator(o => o.MatchSize = 2);
        var queued = Queue(coordinator, 1);
        var roomId = Property(Assert.Single(queued, x => x.SubId == 12118).Data, "roomId").GetString();

        var output = coordinator.Handle(Request(UserId(1), 12026, JsonSerializer.Serialize(new { roomId })));

        Assert.Equal([13026U, 12116U], output.Select(x => x.SubId));
        Assert.All(output, x => Assert.Equal(UserId(1), x.TargetUserId));
        Assert.True(output[1].Push);
        Assert.Equal(roomId, Property(output[1].Data, "cancelPrivateRoomId").GetString());
        Assert.False(string.IsNullOrEmpty(Property(output[1].Data, "battleRoomId").GetString()));
        Assert.Equal([UserId(1)],
            Property(output[1].Data, "cancelPrivateRoomMemberList").EnumerateArray().Select(x => x.GetProperty("userId").GetString()).ToArray());
    }

    [Fact]
    public void CancelMatching_RemovesThePlayerFromTheMatchCount()
    {
        var coordinator = CreateCoordinator(o => o.MatchSize = 2);
        Queue(coordinator, 1);
        coordinator.Handle(Request(UserId(1), 12026, "{}"));

        var second = Queue(coordinator, 2);

        Assert.DoesNotContain(second, x => x.SubId == 12105);
    }

    private static MatchmakingCoordinator CreateCoordinator(Action<BreakerOptions>? configure = null)
    {
        var options = new BreakerOptions
        {
            UdpHost = "127.0.0.1",
            UdpSessionPort = 7102
        };
        configure?.Invoke(options);
        return new(Options.Create(options));
    }

    private static CsmsPacket Request(string userId, uint subId, string data) =>
        new(userId, 3, subId, "025348", data, IsPush: false);

    private static string CreateData(int index) => JsonSerializer.Serialize(new
    {
        gameRule = 0,
        userName = $"Player{index}",
        userRank = index,
        userRivalRank = index + 1,
        appVersion = "1.0",
        blockList = Array.Empty<int>(),
        sdpData = SdpData(index),
        natType = "0",
        userIp = "127.0.0.1",
        platformUserId = UserId(index),
        diarkisNatType = 0
    });

    private static string SdpData(int index) => JsonSerializer.Serialize(new
    {
        platform = 3,
        pf_uid = UserId(index),
        padding = new string('x', 400)
    });

    private static string UserId(int index) => $"10000000000000000{index}";

    private static JsonElement Property(string data, string name) =>
        JsonDocument.Parse(data).RootElement.GetProperty(name);
}
