using System.Text.Json;
using BreakerServer.Configuration;
using BreakerServer.Protocol.Diarkis;
using BreakerServer.Services;
using Microsoft.Extensions.Options;
using Xunit;

namespace BreakerServer.ProtocolTests;

/// <summary>A found match loses a player before its battle (tasks C5 and E8): the others go back to searching and stay in
/// the queue, the missing player does not.</summary>
public sealed class MatchDropoutTests
{
    private static readonly TimeSpan BeforeDeadline = TimeSpan.FromSeconds(25), AfterDeadline = TimeSpan.FromSeconds(35);

    // 12123 makes the game drop the failed match and wait for the next 12105 (FUN_140819d80). A 12116 about somebody
    // else's room does nothing (FUN_140803190), so the player would search on while the server no longer counts it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlayerLeaves_TheOthersSearchOnAndGetTheNextMatch(bool sessionClosed)
    {
        var (matchmaking, _) = Create(matchSize: 3);
        var rooms = new[] { 1, 2, 3 }.Select(i => Queue(matchmaking, i).RoomId).ToArray();
        var first = matchmaking.FindConnectionGroup(User(1))!;

        var output = sessionClosed ? matchmaking.RemoveSession(User(2)) : matchmaking.Handle(Request(User(2), 12002, "{}"));

        Assert.Equal([(User(1), rooms[0]), (User(3), rooms[2])],
            output.Where(x => x.SubId == 12123 && x.Push).Select(x => (x.TargetUserId, Text(x, "roomId"))));
        Assert.DoesNotContain(output, x => x.SubId == 12116);
        Assert.Equal(2, matchmaking.QueueCount);
        Assert.False(matchmaking.IsQueued(User(2)));

        Queue(matchmaking, 4);
        var next = matchmaking.FindConnectionGroup(User(1))!;
        Assert.Equal([User(1), User(3), User(4)], next.HumanUserIds);
        Assert.NotEqual(first.BattleRoomId, next.BattleRoomId);
        Assert.NotEqual(first.ConnectionRoomId, next.ConnectionRoomId);
    }

    [Fact]
    public void PlayerNeverConnects_IsTakenOutAfterTheDeadline()
    {
        var (matchmaking, rooms) = Create(matchSize: 3);
        var parties = new[] { 1, 2, 3 }.Select(i => Queue(matchmaking, i).RoomId).ToArray();
        var now = DateTimeOffset.UtcNow;
        Attach(matchmaking, rooms, 1);
        Attach(matchmaking, rooms, 3);

        Assert.Empty(matchmaking.Tick(now + BeforeDeadline));
        var output = matchmaking.Tick(now + AfterDeadline);

        Assert.Equal([(User(1), 12123U), (User(3), 12123U), (User(2), 12116U)], output.Select(x => (x.TargetUserId, x.SubId)));
        Assert.Equal(parties[1], Text(output[2], "cancelPrivateRoomId"));   // its own room: the game goes back there
        Assert.True(matchmaking.IsQueued(User(1)));
        Assert.True(matchmaking.IsQueued(User(3)));
        Assert.False(matchmaking.IsQueued(User(2)));
        Assert.Empty(matchmaking.Tick(now + AfterDeadline));   // once

        // The next match works: new ids, and the players who were attached before have to attach again.
        Queue(matchmaking, 4);
        foreach (var i in new[] { 1, 3 })
            Assert.DoesNotContain(Attach(matchmaking, rooms, i), x => x.SubId == 22100);
        Assert.Equal(3, Attach(matchmaking, rooms, 4).Count(x => x.SubId == 22100));
    }

    [Fact]
    public void PlayerConnectsAndDropsBeforeEveryoneJoined_CountsAsMissing()
    {
        var (matchmaking, rooms) = Create(matchSize: 3);
        for (var i = 1; i <= 3; i++)
            Queue(matchmaking, i);
        Attach(matchmaking, rooms, 1);
        Attach(matchmaking, rooms, 2);
        rooms.RemoveMember(User(2));
        Attach(matchmaking, rooms, 3);

        var output = matchmaking.Tick(DateTimeOffset.UtcNow + AfterDeadline);

        Assert.Equal([(User(1), 12123U), (User(3), 12123U), (User(2), 12116U)], output.Select(x => (x.TargetUserId, x.SubId)));
    }

    // The old connection closes after the player is already in the next match: that must not touch the new match.
    [Fact]
    public void OldConnectionClosingLate_DoesNotCountAgainstTheNextMatch()
    {
        var (matchmaking, rooms) = Create(matchSize: 2);
        Queue(matchmaking, 1);
        Queue(matchmaking, 2);
        Attach(matchmaking, rooms, 1);
        matchmaking.RemoveSession(User(2));
        Queue(matchmaking, 3);
        Attach(matchmaking, rooms, 3);
        Attach(matchmaking, rooms, 1);   // leaves the old room on the way

        Assert.Empty(matchmaking.Tick(DateTimeOffset.UtcNow + AfterDeadline));
    }

    [Fact]
    public void EveryoneConnected_OrBattleStarted_NoDeadline()
    {
        var (matchmaking, rooms) = Create(matchSize: 2);
        for (var i = 1; i <= 4; i++)
            Queue(matchmaking, i);
        Attach(matchmaking, rooms, 1);
        Attach(matchmaking, rooms, 2);
        rooms.RemoveMember(User(2));   // after all joined: the game's own checks take over
        matchmaking.StartBattle(User(3), User(3));

        Assert.Empty(matchmaking.Tick(DateTimeOffset.UtcNow.AddHours(1)));
        Assert.True(matchmaking.HasConnectionRoom(User(1)));
        Assert.True(matchmaking.HasConnectionRoom(User(4)));
    }

    // battle/result ends the battle for one player at a time. Neither that player nor the rest may be taken for missing.
    [Fact]
    public void FinishedMatch_NoDeadline()
    {
        var (matchmaking, rooms) = Create(matchSize: 2);
        Queue(matchmaking, 1);
        Queue(matchmaking, 2);
        Attach(matchmaking, rooms, 1);
        Attach(matchmaking, rooms, 2);
        matchmaking.StartBattle(User(1), User(1));

        foreach (var i in new[] { 1, 2 })
        {
            matchmaking.CompleteBattle(User(i));
            Assert.Empty(matchmaking.Tick(DateTimeOffset.UtcNow.AddHours(1)));
        }
    }

    // Bots never connect: only the humans count.
    [Fact]
    public void MatchFilledWithBots_NoDeadlineOnceTheHumanConnected()
    {
        var (matchmaking, rooms) = Create(matchSize: 8, fillWithBots: true);
        Queue(matchmaking, 1);
        var formed = DateTimeOffset.UtcNow.AddSeconds(31);
        Assert.Contains(matchmaking.Tick(formed), x => x.SubId == 12105);
        Attach(matchmaking, rooms, 1);

        Assert.Empty(matchmaking.Tick(formed + AfterDeadline));
        matchmaking.StartBattle(User(1), User(1));
        matchmaking.CompleteBattle(User(1));
        Assert.Empty(matchmaking.Tick(formed.AddHours(1)));
    }

    // 12116 names a room, not a player: the leaver's whole party goes back to it (FUN_140803190).
    [Fact]
    public void PartyMateLeaves_ThePartyStopsSearching()
    {
        var (matchmaking, _) = Create(matchSize: 3);
        var party = Create(matchmaking, 1);
        matchmaking.Handle(Request(User(2), 12001, JsonSerializer.Serialize(new { roomId = party })));
        matchmaking.Handle(Request(User(1), 12017, "{}"));
        matchmaking.Handle(Request(User(2), 12017, "{}"));
        Queue(matchmaking, 3);

        var output = matchmaking.RemoveSession(User(1));

        Assert.Equal([(User(2), 12116U), (User(3), 12123U)], output.Select(x => (x.TargetUserId, x.SubId)));
        Assert.Equal(party, Text(output[0], "cancelPrivateRoomId"));
        Assert.False(matchmaking.IsQueued(User(2)));
        Assert.True(matchmaking.IsQueued(User(3)));
    }

    private static (MatchmakingCoordinator, ConnectionRoomCoordinator) Create(int matchSize, bool fillWithBots = false)
    {
        var matchmaking = new MatchmakingCoordinator(Options.Create(
            new BreakerOptions { UdpHost = "127.0.0.1", UdpSessionPort = 7102, MatchSize = matchSize, FillWithBots = fillWithBots }));
        return (matchmaking, new ConnectionRoomCoordinator(matchmaking));
    }

    private static string Create(MatchmakingCoordinator matchmaking, int index) =>
        Text(matchmaking.Handle(Request(User(index), 12000, "{\"gameRule\":0}"))[0], "roomId");

    private static (string RoomId, IReadOnlyList<OutgoingCsms> Output) Queue(MatchmakingCoordinator matchmaking, int index)
    {
        var roomId = Create(matchmaking, index);
        return (roomId, matchmaking.Handle(Request(User(index), 12017, JsonSerializer.Serialize(new { roomId }))));
    }

    private static IReadOnlyList<OutgoingCsms> Attach(MatchmakingCoordinator matchmaking, ConnectionRoomCoordinator rooms, int index) =>
        rooms.Handle(Request(User(index), 22001, JsonSerializer.Serialize(
            new { connectionRoomId = matchmaking.FindConnectionGroup(User(index))!.ConnectionRoomId })));

    private static CsmsPacket Request(string userId, uint subId, string data) => new(userId, 3, subId, "025348", data, IsPush: false);

    private static string Text(OutgoingCsms message, string name) =>
        JsonDocument.Parse(message.Data).RootElement.GetProperty(name).GetString()!;

    private static string User(int index) => $"10000000000000000{index}";
}
