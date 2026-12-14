using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using BreakerServer.Configuration;
using BreakerServer.Network;
using BreakerServer.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BreakerServer.ProtocolTests.Harness;

/// <summary>
/// Protocol harness (roadmap M2a): synthetic clients play the real client's side of casual matchmaking over the
/// encrypted UDP path, in the message format the live game used (Nov 10-12, bots mode). The single-client bots run
/// proves the harness matches what the game accepts; the two-player run is the target for M2b.
/// </summary>
public sealed class CasualMatchmakingHarnessTests
{
    [Fact]
    public async Task BotsMode_OneClient_ReachesMatchFoundAndConnectionRoom()
    {
        await using var server = await HarnessServer.StartAsync("bots");
        using var client = await server.ConnectAsync("client1", 1);

        await CasualFlow.QueueAsync(client, desiredRole: 11);

        var found = await client.ExpectAsync(12105, "match found", TimeSpan.FromSeconds(15));
        var roles = found.Data["roleList"]!.AsArray();
        Assert.Contains(roles, r => (string?)r!["userId"] == client.UserId && (int?)r["role"] == 11);
        Assert.False(string.IsNullOrEmpty((string?)found.Data["battleRoomId"]));
        Assert.Equal("1000", (string?)found.Data["stageId"]);   // "unselected" is sent as stage 1000

        var connection = await client.ExpectAsync(12119, "connection room handout", TimeSpan.FromSeconds(5));
        Assert.False(string.IsNullOrEmpty((string?)connection.Data["connectionRoomId"]));
        Assert.Equal(server.Options.UdpHost, (string?)connection.Data["serverIp"]);
        Assert.Equal(server.Options.UdpSessionPort, (int?)connection.Data["serverPort"]);
    }

    [Fact]
    public async Task BotsMode_RoleRequest_MemberListIsPagedOneMemberPerMessage()
    {
        await using var server = await HarnessServer.StartAsync("bots");
        using var client = await server.ConnectAsync("client1", 1);

        await client.SendAsync(12000, CasualFlow.CreateBody(client));
        await client.ExpectAsync(13000, "room create");
        await client.SendAsync(12012, new JsonObject { ["desiredRole"] = 11, ["desiredStageId"] = "unselected" });
        await client.ExpectAsync(13012, "role request");

        // Live rules: one member per message, total = number of pages, serial = this page (1-based).
        var page = await client.ExpectAsync(12101, "member list");
        Assert.Equal(1, (int?)page.Data["serial"]);
        Assert.Equal(1, (int?)page.Data["total"]);   // the party holds only this player
        var member = Assert.Single(page.Data["roomMemberList"]!.AsArray())!;
        Assert.Equal(client.UserId, (string?)member["userId"]);
        Assert.IsType<JsonObject>(member["userData"]);   // an object, not JSON text
        Assert.Equal("String", member["userData"]!["desiredStageId"]!.GetValueKind().ToString());
    }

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

    [Fact]
    public async Task PlayersMode_FinWhileQueued_LeavesNoState()
    {
        await using var server = await HarnessServer.StartAsync("players");
        using var client = await server.ConnectAsync("client1", 1);
        await CasualFlow.QueueAsync(client, desiredRole: 11);
        Assert.Equal(1, server.Coordinator.PlayerCount);

        await client.FinAsync();

        await PollAsync(() => server.Coordinator.PlayerCount == 0);
        Assert.Equal(0, server.Coordinator.PlayerCount);
        Assert.Equal(0, server.Coordinator.QueueCount);
    }

    [Fact]
    public async Task PlayersMode_GameMessageClaimingAnotherUser_IsDropped()
    {
        // Review I3: keys issued to user 2 cannot create a room or queue as user 1.
        await using var server = await HarnessServer.StartAsync("players");
        using var impostor = await server.ConnectWithKeysOfAsync("client1", 1, keyOwner: 2);
        await impostor.SendAsync(12000, CasualFlow.CreateBody(impostor));
        await impostor.SendAsync(12012, new JsonObject { ["desiredRole"] = 11, ["desiredStageId"] = "unselected" });
        await impostor.SendAsync(12017, new JsonObject());
        await Task.Delay(500);

        Assert.False(server.Coordinator.IsQueued(GameClient.HarnessUserId(1)));
        Assert.Equal(0, server.Coordinator.PlayerCount);

        using var owner = await server.ConnectAsync("client1", 1);   // keys issued to user 1 itself
        await CasualFlow.QueueAsync(owner, desiredRole: 11);
        Assert.True(server.Coordinator.IsQueued(GameClient.HarnessUserId(1)));
    }

    [Fact]
    public async Task PlayersMode_OldSessionFin_KeepsTheNewSessionsPlayerQueued()
    {
        await using var server = await HarnessServer.StartAsync("players");
        using var oldSession = await server.ConnectAsync("client1", 1);
        using var newSession = await server.ConnectAsync("client1", 1);   // game restart: new sid, same user id
        await oldSession.SendAsync(12000, CasualFlow.CreateBody(oldSession));
        await oldSession.ExpectAsync(13000, "old session room create");
        await CasualFlow.QueueAsync(newSession, desiredRole: 11);
        Assert.True(server.Coordinator.IsQueued(GameClient.HarnessUserId(1)));

        await oldSession.FinAsync();
        await Task.Delay(300);

        Assert.True(server.Coordinator.IsQueued(GameClient.HarnessUserId(1)));
        Assert.Equal(1, server.Coordinator.PlayerCount);
    }

    [Fact]
    public async Task PlayersMode_MalformedCasualBody_StillGetsAReply()
    {
        await using var server = await HarnessServer.StartAsync("players");
        using var client = await server.ConnectAsync("client1", 1);
        await CasualFlow.QueueAsync(client, desiredRole: 11);

        await client.SendJsonTextAsync(12005, "[]");
        var reply = await client.ExpectAsync(13005, "malformed 12005");
        Assert.Equal(0, (int?)reply.Data["status"]);

        await client.SendAsync(12006, new JsonObject());
        await client.ExpectAsync(13006, "12006 after the malformed request");
    }

    [Fact]
    public async Task PlayersMode_LeaveRequest_IsAnsweredAndClearsTheQueue()
    {
        await using var server = await HarnessServer.StartAsync("players");
        using var client = await server.ConnectAsync("client1", 1);
        await CasualFlow.QueueAsync(client, desiredRole: 11);
        Assert.Equal(1, server.Coordinator.QueueCount);

        await client.SendAsync(12002, new JsonObject());
        var reply = await client.ExpectAsync(13002, "room leave");

        Assert.Equal(0, (int?)reply.Data["status"]);
        await PollAsync(() => server.Coordinator.QueueCount == 0);
        Assert.Equal(0, server.Coordinator.QueueCount);
    }

    [Fact]
    public async Task PlayersMode_FinAfterMatchFound_TheOtherPlayerSearchesOn()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var a = await server.ConnectAsync("client1", 1);
        using var b = await server.ConnectAsync("client2", 2);
        await CasualFlow.QueueAsync(a, desiredRole: 10);
        await CasualFlow.QueueAsync(b, desiredRole: 11);

        await a.FinAsync();

        await b.ExpectAsync(12123, "match lost");
        await PollAsync(() => server.Coordinator.PlayerCount == 1);
        Assert.False(server.Coordinator.HasConnectionRoom(b.UserId));
        Assert.True(server.Coordinator.IsQueued(b.UserId));
    }

    [Fact]
    public async Task PlayersMode_LeaveRightAfterMatchFound_NoStaleMatchFound()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var a = await server.ConnectAsync("client1", 1);
        using var b = await server.ConnectAsync("client2", 2);
        await CasualFlow.QueueAsync(a, desiredRole: 10);
        await CasualFlow.QueueAsync(b, desiredRole: 11);

        await b.FinAsync();

        await a.ExpectAsync(12123, "match lost");
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.DoesNotContain(a.Received, r => r.Id is 12105 or 12119);
    }

    private static async Task PollAsync(Func<bool> condition)
    {
        for (var i = 0; i < 40 && !condition(); i++)
            await Task.Delay(50);
    }

    /// <summary>Both players ask for Raider: the first queued is the only Raider, the second plays Survivor.</summary>
    [Fact]
    public async Task PlayersMode_BothWantRaider_FirstQueuedHosts()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var a = await server.ConnectAsync("client1", 1);
        using var b = await server.ConnectAsync("client2", 2);

        await CasualFlow.QueueAsync(a, desiredRole: 10);
        await CasualFlow.QueueAsync(b, desiredRole: 10);

        foreach (var client in new[] { a, b })
        {
            var found = await client.ExpectAsync(12105, "match found", TimeSpan.FromSeconds(15));
            var roles = found.Data["roleList"]!.AsArray()
                .Select(r => ((string?)r!["userId"], (int?)r["role"])).OrderBy(r => r.Item1).ToArray();
            Assert.Equal([(a.UserId, (int?)10), (b.UserId, (int?)11)], roles);
        }
    }

    /// <summary>Two real players (MatchSize 2) reach match found with each other in the role list (10 = Raider,
    /// 11 = Survivor), the same battle room and the same connection room, each on its own header.</summary>
    [Fact]
    public async Task PlayersMode_TwoClients_SharePracticeRoom()
    {
        await using var server = await HarnessServer.StartAsync("players");
        using var owner = await server.ConnectAsync("owner", 1);
        using var friend = await server.ConnectAsync("friend", 2);

        await owner.SendAsync(32000, CasualFlow.CreateBody(owner));
        var roomId = (string?)(await owner.ExpectAsync(33000, "practice room create")).Data["roomId"];
        await friend.SendAsync(32001, new JsonObject { ["roomId"] = roomId, ["userName"] = "friend" });
        Assert.Equal(roomId, (string?)(await friend.ExpectAsync(33001, "practice room join")).Data["roomId"]);
        Assert.Equal(2, (int?)(await owner.ExpectAsync(32101, "owner sees the friend")).Data["total"]);

        await owner.SendAsync(32017, new JsonObject { ["roomId"] = roomId });
        await owner.ExpectAsync(33017, "open");
        await owner.ExpectAsync(32118, "open notice");
        var found = await friend.ExpectAsync(32105, "match found", TimeSpan.FromSeconds(5));
        Assert.Equal(2, found.Data["roleList"]!.AsArray().Count);
        var binding = await friend.ExpectAsync(32119, "connection room handout", TimeSpan.FromSeconds(5));
        Assert.Equal(server.Options.UdpSessionPort, (int?)binding.Data["serverPort"]);
    }

    [Fact]
    public async Task PlayersMode_TwoClients_ReachTheSameMatch()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var a = await server.ConnectAsync("client1", 1);
        using var b = await server.ConnectAsync("client2", 2);

        await CasualFlow.QueueAsync(a, desiredRole: 10);
        await CasualFlow.QueueAsync(b, desiredRole: 11);

        var foundA = await a.ExpectAsync(12105, "match found", TimeSpan.FromSeconds(15));
        var foundB = await b.ExpectAsync(12105, "match found", TimeSpan.FromSeconds(15));
        Assert.Equal(a.UserId, foundA.UserId);   // each push carries its target's own header
        Assert.Equal(b.UserId, foundB.UserId);
        Assert.Equal((string?)foundA.Data["battleRoomId"], (string?)foundB.Data["battleRoomId"]);
        foreach (var found in new[] { foundA, foundB })
        {
            var roles = found.Data["roleList"]!.AsArray()
                .Select(r => ((string?)r!["userId"], (int?)r["role"])).OrderBy(r => r.Item1).ToArray();
            Assert.Equal([(a.UserId, (int?)10), (b.UserId, (int?)11)], roles);
        }

        foreach (var client in new[] { a, b })
        {
            var ids = client.Received.Select(r => r.Id).ToList();
            Assert.True(ids.LastIndexOf(12118) < ids.IndexOf(12105), $"[{client.Name}] 12105 before 12118: {client.Describe()}");
            var pages = client.Received.Where(r => r.Id == 12102 && (int?)r.Data["total"] == 2).ToList();
            Assert.Equal(2, pages.Count);
            Assert.Equivalent(new[] { a.UserId, b.UserId },
                pages.Select(p => (string?)Assert.Single(p.Data["roomMemberList"]!.AsArray())!["userId"]).ToArray());
        }

        var connectionA = (await a.ExpectAsync(12119, "connection room handout")).Data;
        var connectionB = (await b.ExpectAsync(12119, "connection room handout")).Data;
        Assert.Equal((string?)connectionA["connectionRoomId"], (string?)connectionB["connectionRoomId"]);
        Assert.Equal(server.Options.UdpSessionPort, (int?)connectionA["serverPort"]);
        Assert.Equal(server.Options.UdpSessionPort, (int?)connectionB["serverPort"]);
    }

    /// <summary>Acceptance (milestone B): n real clients reach one match: one room, one host, the right bot count.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task PlayersMode_NClients_ReachOneMatch(int n)
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = n);
        var clients = new List<GameClient>();
        try
        {
            for (var i = 1; i <= n; i++)
                clients.Add(await server.ConnectAsync($"client{i}", i));

            await Task.WhenAll(clients.Select((c, i) => CasualFlow.QueueAsync(c, desiredRole: i == 0 ? 10 : 11)));

            var found = new List<GameReply>();
            foreach (var c in clients)
                found.Add(await c.ExpectAsync(12105, "match found", TimeSpan.FromSeconds(15)));
            foreach (var c in clients)
                await c.ExpectAsync(12119, "connection room handout", TimeSpan.FromSeconds(5));

            AssertOneMatch(clients, found, expectedBots: 0);
            // Client 1 is the only one who asked for Raider, so it hosts.
            Assert.Equal(clients[0].UserId, RoleOf(found[0], 10));
        }
        finally
        {
            foreach (var c in clients) c.Dispose();
        }
    }

    [Fact]
    public async Task PlayersMode_TwoHumansSixBots_ReachOneMatch()
    {
        await using var server = await HarnessServer.StartAsync("players", o =>
        {
            o.MatchSize = 8;
            o.MinHumans = 2;
            o.FillWithBots = true;
            o.FillAfterSeconds = 1;
        });
        using var a = await server.ConnectAsync("client1", 1);
        using var b = await server.ConnectAsync("client2", 2);
        var clients = new[] { a, b };

        await Task.WhenAll(CasualFlow.QueueAsync(a, desiredRole: 10), CasualFlow.QueueAsync(b, desiredRole: 11));

        var found = new List<GameReply>();
        foreach (var c in clients)
            found.Add(await c.ExpectAsync(12105, "match found", TimeSpan.FromSeconds(15)));
        foreach (var c in clients)
            await c.ExpectAsync(12119, "connection room handout", TimeSpan.FromSeconds(5));

        AssertOneMatch(clients, found, expectedBots: 6);
    }

    [Fact]
    public async Task PlayersMode_NinthPlayer_WaitsForTheNextMatch()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 8);
        var clients = new List<GameClient>();
        try
        {
            for (var i = 1; i <= 9; i++)
                clients.Add(await server.ConnectAsync($"client{i}", i));

            await Task.WhenAll(clients.Select(c => CasualFlow.QueueAsync(c, desiredRole: 11)));

            // A client only reads its socket inside ExpectAsync, so every client waits for 12105 for the same
            // 5 s window; the one left over times out (the brief's negative window).
            var outcomes = await Task.WhenAll(clients.Select(async c =>
            {
                try
                {
                    await c.ExpectAsync(12105, "match found", TimeSpan.FromSeconds(5));
                    return true;
                }
                catch (Xunit.Sdk.XunitException)
                {
                    return false;
                }
            }));

            var matched = clients.Where((_, i) => outcomes[i]).ToList();
            Assert.Equal(8, matched.Count);
            Assert.Equal(1, server.Coordinator.QueueCount);
            var waiting = clients.Single(c => !matched.Contains(c));
            Assert.DoesNotContain(waiting.Received, r => r.Id is 12105 or 12119);
        }
        finally
        {
            foreach (var c in clients) c.Dispose();
        }
    }

    private static string? RoleOf(GameReply found, int role) =>
        found.Data["roleList"]!.AsArray().Where(r => (int?)r!["role"] == role).Select(r => (string?)r!["userId"]).FirstOrDefault();

    /// <summary>One match for everyone: same battle room, same role list (all users, exactly one Raider), the
    /// Raider as room owner, 12102 total = humans + bots, and the same connection room.</summary>
    private static void AssertOneMatch(IReadOnlyList<GameClient> clients, IReadOnlyList<GameReply> found, int expectedBots)
    {
        var users = clients.Select(c => c.UserId).OrderBy(u => u, StringComparer.Ordinal).ToArray();
        var battleRoomId = (string?)found[0].Data["battleRoomId"];
        Assert.False(string.IsNullOrEmpty(battleRoomId));
        var host = RoleOf(found[0], 10);
        Assert.NotNull(host);
        var connectionRoomId = (string?)clients[0].Received.First(r => r.Id == 12119).Data["connectionRoomId"];
        Assert.False(string.IsNullOrEmpty(connectionRoomId));

        for (var i = 0; i < clients.Count; i++)
        {
            var client = clients[i];
            Assert.Equal(battleRoomId, (string?)found[i].Data["battleRoomId"]);
            var roles = found[i].Data["roleList"]!.AsArray();
            Assert.Equal(users, roles.Select(r => (string?)r!["userId"]).OrderBy(u => u, StringComparer.Ordinal).ToArray());
            Assert.Equal(1, roles.Count(r => (int?)r!["role"] == 10));
            Assert.Equal(host, RoleOf(found[i], 10));

            // Only the match-found pages: the party-only "search" page has its own battleRoomId.
            var pages = client.Received.Where(r => r.Id == 12102 && (string?)r.Data["battleRoomId"] == battleRoomId).ToList();
            Assert.Equal(clients.Count + expectedBots, pages.Count);
            Assert.All(pages, p =>
            {
                Assert.Equal(clients.Count + expectedBots, (int?)p.Data["total"]);
                Assert.Equal(host, (string?)p.Data["roomOwnerUserId"]);
            });
            var members = pages.Select(p => (string?)Assert.Single(p.Data["roomMemberList"]!.AsArray())!["userId"]).ToList();
            Assert.Equal(expectedBots, members.Count(m => m!.StartsWith("BOT", StringComparison.Ordinal)));
            Assert.Equal(users, members.Where(m => !m!.StartsWith("BOT", StringComparison.Ordinal))
                .OrderBy(u => u, StringComparer.Ordinal).ToArray());

            var connection = client.Received.Single(r => r.Id == 12119);
            Assert.Equal(connectionRoomId, (string?)connection.Data["connectionRoomId"]);
        }
    }

    [Theory]
    [InlineData(12004)]
    [InlineData(12006)]
    [InlineData(12008)]
    [InlineData(12011)]
    [InlineData(12099)]
    public async Task PlayersMode_EveryCasualRequestIsAnswered(int id)
    {
        await using var server = await HarnessServer.StartAsync("players");
        using var client = await server.ConnectAsync("client1", 1);
        await client.SendAsync(12000, CasualFlow.CreateBody(client));
        var created = await client.ExpectAsync(13000, "room create");
        var roomId = (string?)created.Data["roomId"];

        await client.SendAsync(id, new JsonObject { ["roomId"] = roomId });
        var reply = await client.ExpectAsync(id + 1000, $"reply to {id}");
        Assert.Equal(0, (int?)reply.Data["status"]);
        if (id == 12006)
            Assert.IsType<JsonObject>(reply.Data["roomData"]);
        if (id == 12008)
        {
            Assert.Equal(roomId, (string?)reply.Data["roomId"]);
            Assert.Equal(client.UserId, (string?)reply.Data["roomOwnerUserId"]);
        }

        await client.SendAsync(12004, new JsonObject { ["roomId"] = roomId });
        await client.ExpectAsync(12101, "member list");
    }

    /// <summary>A player who leaves after the match formed: the delayed 12105/12119 are skipped for everyone; the server keeps serving.</summary>
    [Fact]
    public async Task DelayedPushToClosedSession_IsSkipped()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var a = await server.ConnectAsync("client1", 1);
        using var b = await server.ConnectAsync("client2", 2);
        await CasualFlow.QueueAsync(a, desiredRole: 10);

        await CasualFlow.QueueAsync(b, desiredRole: 11, finAfterMatchFormed: true);

        // b left right after the match formed: a is told (12123) and gets no stale 12105/12119; b gets none either.
        await a.ExpectAsync(12123, "match lost", TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.DoesNotContain(a.Received, r => r.Id is 12105 or 12119);

        // b's socket is still open: a 12105 or 12119 sent to it would arrive. None may.
        await Assert.ThrowsAsync<Xunit.Sdk.XunitException>(
            () => b.ExpectAsync(12105, "must not arrive", TimeSpan.FromSeconds(4)));
        Assert.DoesNotContain(b.Received, r => r.Id is 12105 or 12119);

        // a is still in the queue: the next player gets a match with it.
        using var c = await server.ConnectAsync("client3", 3);
        await CasualFlow.QueueAsync(c, desiredRole: 11);
        foreach (var client in new[] { a, c })
        {
            var found = await client.ExpectAsync(12105, "next match found", TimeSpan.FromSeconds(15));
            Assert.Equal([a.UserId, c.UserId], found.Data["roleList"]!.AsArray().Select(r => (string?)r!["userId"]).Order());
        }
    }

    /// <summary>Acceptance (C1): after match found, the n humans attach to one connection room on the session
    /// listener with the live GameMessage frame (host 22000 {battleRoomId}, the others 22001 {connectionRoomId}),
    /// each gets its reply with one diarkisRoomId, then one 22100 listing everyone (a non-host after the host's SDP,
    /// E0); no redirect.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task PlayersMode_NClients_AllJoinOneConnectionRoom(int n)
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = n);
        var matching = new List<GameClient>();
        var sessions = new List<GameClient>();
        try
        {
            for (var i = 1; i <= n; i++)
                matching.Add(await server.ConnectAsync($"client{i}", i));
            await Task.WhenAll(matching.Select((c, i) => CasualFlow.QueueAsync(c, desiredRole: i == 0 ? 10 : 11)));
            var found = new List<GameReply>();
            foreach (var c in matching)
                found.Add(await c.ExpectAsync(12105, "match found", TimeSpan.FromSeconds(15)));
            var handout = new List<GameReply>();
            foreach (var c in matching)
                handout.Add(await c.ExpectAsync(12119, "connection room handout"));
            var battleRoomId = (string)found[0].Data["battleRoomId"]!;
            var connectionRoomId = (string)handout[0].Data["connectionRoomId"]!;
            var host = RoleOf(found[0], 10)!;

            for (var i = 1; i <= n; i++)
                sessions.Add(await server.ConnectSessionAsync($"session{i}", i));
            await Task.WhenAll(sessions.Select(s => s.UserId == host
                ? s.SendAsync(22000, new JsonObject { ["connectionRoomId"] = battleRoomId })
                : s.SendAsync(22001, new JsonObject { ["connectionRoomId"] = connectionRoomId })));

            var replies = await Task.WhenAll(sessions.Select(s => s.ExpectAsync(s.UserId == host ? 23000 : 23001, "attach reply")));
            for (var i = 0; i < n; i++)
            {
                Assert.Equal(0, (int?)replies[i].Data["status"]);
                Assert.Equal(sessions[i].LastSerial, replies[i].Serial);
                Assert.Equal(battleRoomId + "-conn", (string?)replies[i].Data["diarkisRoomId"]);
            }
            // The host's 22100 comes with the last attach; the non-hosts' after the host's SDP (E0).
            await sessions.Single(s => s.UserId == host).ExpectAsync(22100, "all joined (host)");
            await ConnectionFlow.PublishHostSdpAsync(new HarnessMatch(matching, sessions, battleRoomId, connectionRoomId, host));
            // Players-mode 22xxx never redirects. This 1 s wait also drains any extra 22100 into Received.
            await Task.WhenAll(sessions.Select(s => Assert.ThrowsAsync<Xunit.Sdk.XunitException>(
                () => s.ExpectRoomCommandAsync(0x0002, "no redirect", TimeSpan.FromSeconds(1)))));

            var users = sessions.Select(s => s.UserId).OrderBy(u => u, StringComparer.Ordinal).ToArray();
            for (var i = 0; i < n; i++)
            {
                var s = sessions[i];
                var reply = replies[i];
                var joined = s.Received.First(r => r.Id == 22100);
                Assert.Equal(s.UserId, joined.UserId);   // the push carries this player's own header
                Assert.Equal(users, joined.Data["roomMemberList"]!.AsArray()
                    .Select(m => (string?)m!["userId"]).OrderBy(u => u, StringComparer.Ordinal).ToArray());
                Assert.Equal(1, s.Received.Count(r => r.Id == 22100));
                var received = s.Received.ToList();
                Assert.True(received.FindIndex(r => r.Id == 22100) > received.FindIndex(r => r.Id == reply.Id),
                    $"[{s.Name}] 22100 before the attach reply: {s.Describe()}");
            }

            Assert.Equal(1, server.ConnectionRooms.RoomCount);
            Assert.Equal(n, server.ConnectionRooms.MemberCount);
        }
        finally
        {
            foreach (var c in matching.Concat(sessions)) c.Dispose();
        }
    }

    /// <summary>22100 goes out only when the last human attached (roadmap M2c). Here the host publishes its SDP
    /// before the non-host attaches (E0): the late joiner gets 23001, the stored host SDP as 22104, then 22100; the
    /// host gets 22100 with the last attach.</summary>
    [Fact]
    public async Task PlayersMode_AllJoinedWaitsForTheLastMember()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var matchA = await server.ConnectAsync("client1", 1);
        using var matchB = await server.ConnectAsync("client2", 2);
        await Task.WhenAll(CasualFlow.QueueAsync(matchA, desiredRole: 10), CasualFlow.QueueAsync(matchB, desiredRole: 11));
        var battleRoomId = (string)(await matchA.ExpectAsync(12105, "match found", TimeSpan.FromSeconds(15))).Data["battleRoomId"]!;
        await matchB.ExpectAsync(12105, "match found", TimeSpan.FromSeconds(15));
        await matchA.ExpectAsync(12119, "connection room handout");
        var connectionRoomId = (string)(await matchB.ExpectAsync(12119, "connection room handout")).Data["connectionRoomId"]!;

        using var a = await server.ConnectSessionAsync("session1", 1);
        using var b = await server.ConnectSessionAsync("session2", 2);
        await a.SendAsync(22000, new JsonObject { ["connectionRoomId"] = battleRoomId });
        await a.ExpectAsync(23000, "host attach");
        var hostSdp = CasualFlow.Sdp(matchA, ableRematch: true);
        await a.SendAsync(22004, new JsonObject { ["connectionRoomId"] = battleRoomId, ["sdpData"] = hostSdp });
        await a.ExpectAsync(23004, "host sdp before the last attach");
        await Assert.ThrowsAsync<Xunit.Sdk.XunitException>(() => a.ExpectAsync(22100, "early", TimeSpan.FromSeconds(1)));

        await b.SendAsync(22001, new JsonObject { ["connectionRoomId"] = connectionRoomId });
        await b.ExpectAsync(23001, "second attach");
        var push = await b.ExpectAsync(22104, "stored host sdp");
        Assert.Equal(a.UserId, (string?)push.Data["userId"]);
        Assert.Equal(hostSdp, (string?)push.Data["sdpData"], StringComparer.Ordinal);
        foreach (var client in new[] { a, b })
        {
            var joined = await client.ExpectAsync(22100, "all joined");
            Assert.Equal(new[] { a.UserId, b.UserId }.Order(StringComparer.Ordinal), joined.Data["roomMemberList"]!.AsArray()
                .Select(m => (string)m!["userId"]!).Order(StringComparer.Ordinal));
        }
        Assert.Equal(new[] { 23001, 22104, 22100 }, b.Received.Select(r => r.Id));
    }

    /// <summary>E0 (live runs 20261130-095711 and -103307): the host (the 22000 sender) gets 22100 with the last
    /// attach; no non-host gets 22100 before the host's 22004. Each non-host then gets the host's SDP as 22104 and
    /// then 22100 (decomp: the non-host needs the host's p2p_room_id once 23001 and 22100 are in; with 22100 first
    /// the live non-host left with error 320001612).</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task PlayersMode_NonHostsGetAllJoinedOnlyAfterHostSdp(int n)
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = n);
        using var match = await ConnectionFlow.AttachAllAsync(server, n);
        var nonHosts = match.Sessions.Where(s => s.UserId != match.HostUserId).ToArray();

        await Task.WhenAll(nonHosts.Select(s => Assert.ThrowsAsync<Xunit.Sdk.XunitException>(
            () => s.ExpectAsync(22100, "no 22100 before the host sdp", TimeSpan.FromSeconds(1)))));
        Assert.All(nonHosts, s => Assert.DoesNotContain(s.Received, r => r.Id == 22100));

        await ConnectionFlow.PublishHostSdpAsync(match);
        // Exactly one 22100 each: the 1 s wait drains anything still in flight into Received.
        await Task.WhenAll(match.Sessions.Select(s => Assert.ThrowsAsync<Xunit.Sdk.XunitException>(
            () => s.ExpectAsync(22100, "no extra 22100", TimeSpan.FromSeconds(1)))));
        Assert.All(match.Sessions, s => Assert.Equal(1, s.Received.Count(r => r.Id == 22100)));
    }

    /// <summary>Heartbeat (cmd 1, decomp diarkis_room_commands.md): bytes 0-7 are the client's clock, whatever they
    /// are (bytes 4-7 = <c>A2 01 00 00</c> since 21 Nov 2026, not a marker); on the first heartbeat a text list of the
    /// client's local addresses follows. The session listener stores those and the address it sees, and the
    /// connection room gets both. The reply is [01][the 8 time bytes as received][the server-seen "ip:port"]. A later
    /// 8-byte heartbeat carries no addresses and keeps the stored ones.</summary>
    [Fact]
    public async Task PlayersMode_Heartbeat_StoresTheServerSeenAndLocalAddresses()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var match = await ConnectionFlow.AttachAllAsync(server, 2);

        Assert.Equal("100.64.42.37:50197", match.Sessions[0].LocalAddress);
        foreach (var s in match.Sessions)
        {
            var seen = $"127.0.0.1:{s.Port}";
            var reply = await s.ExpectRoomCommandAsync(1, "first heartbeat reply");
            Assert.Equal([0x01, .. GameClient.InitTime, .. System.Text.Encoding.ASCII.GetBytes(seen)], reply.Plaintext);
            var (serverSeen, locals) = server.ConnectionRooms.Endpoints(s.UserId);
            Assert.Equal(seen, serverSeen);
            Assert.Equal([s.LocalAddress], locals);
        }

        var first = match.Sessions[0];
        byte[] time = [0x10, 0x20, 0x30, 0x40, 0xA2, 0x01, 0x00, 0x00];
        await first.SendRoomCommandAsync(1, 0, time);
        var later = await first.ExpectRoomCommandAsync(1, "8-byte heartbeat reply");
        Assert.Equal([0x01, .. time, .. System.Text.Encoding.ASCII.GetBytes($"127.0.0.1:{first.Port}")], later.Plaintext);
        var (laterSeen, laterLocals) = server.ConnectionRooms.Endpoints(first.UserId);
        Assert.Equal($"127.0.0.1:{first.Port}", laterSeen);
        Assert.Equal([first.LocalAddress], laterLocals);
    }

    /// <summary>Room command 115 (RoomRegister) from a member gets the bots-mode answer (status 1, empty).</summary>
    [Fact]
    public async Task PlayersMode_RoomRegisterFromMember_GetsTheBotsModeAnswer()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var match = await ConnectionFlow.AllJoinedAsync(server, 2);
        var host = match.Sessions.Single(s => s.UserId == match.HostUserId);

        await host.SendRoomCommandAsync(115, 1, "register"u8.ToArray());
        var registered = await host.ExpectRoomCommandAsync(115, "room register");
        Assert.Equal((byte?)1, registered.Status);
        Assert.Equal(1, registered.Version);
        Assert.Empty(registered.Plaintext);
    }

    /// <summary>127 RoomStartP2PSync end to end (heartbeat addresses -> connection room -> push): no response; both
    /// members get one 127 push (version 1, status 0xFF) with the same keys and both members' address lists, each
    /// starting with the "ip:port" of that member's heartbeat reply, then its local address. Replaces the old check
    /// that 127 stays unanswered (the client then never got peers; decomp diarkis_room_commands.md).</summary>
    [Fact]
    public async Task PlayersMode_StartP2PSync_PushesEveryMembersAddressesToEveryMember()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var match = await ConnectionFlow.AllJoinedAsync(server, 2);
        var host = match.Sessions.Single(s => s.UserId == match.HostUserId);

        await host.SendRoomCommandAsync(127, 1, [0]);
        var pushes = await Task.WhenAll(match.Sessions.Select(s => s.ExpectRoomCommandAsync(127, "127 push")));
        Assert.All(pushes, p =>
        {
            Assert.Equal(1, p.Version);
            Assert.Equal((byte?)0xFF, p.Status);
        });
        var parsed = pushes.Select(p => ConnectionRoomCoordinatorTests.ReadP2PSync(p.Plaintext)).ToArray();
        Assert.Equal(parsed[0].Keys, parsed[1].Keys);
        foreach (var (_, peers) in parsed)
        {
            Assert.Equal(match.Sessions.Select(s => s.UserId).Order(StringComparer.Ordinal), peers.Select(p => p.Id).Order(StringComparer.Ordinal));
            foreach (var s in match.Sessions)
                Assert.Equal([$"127.0.0.1:{s.Port}"], peers.Single(p => p.Id == s.UserId).Addresses);   // server-seen only
        }

        // No response, and no second push: exactly one 127 each.
        await Task.WhenAll(match.Sessions.Select(s => Assert.ThrowsAsync<Xunit.Sdk.XunitException>(
            () => s.ExpectRoomCommandAsync(127, "only one 127", TimeSpan.FromSeconds(1)))));
    }

    /// <summary>RoomLeave (cmd 102, version 1) from a member keyed by the 32-character token is answered with the
    /// bots-mode reply (status 1, empty) each time; the live client sends it twice at match end.</summary>
    [Fact]
    public async Task PlayersMode_RoomLeaveFromMember_GetsTheBotsModeAnswer()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var match = await ConnectionFlow.AllJoinedAsync(server, 2);
        var host = match.Sessions.Single(s => s.UserId == match.HostUserId);
        Assert.Equal(32, host.UserId.Length);

        byte[][] bodies =
        [
            System.Text.Encoding.ASCII.GetBytes($"{match.BattleRoomId}-conn{host.UserId}"),
            System.Text.Encoding.ASCII.GetBytes(host.UserId),
        ];
        foreach (var body in bodies)
        {
            await host.SendRoomCommandAsync(102, 1, body);
            var left = await host.ExpectRoomCommandAsync(102, "room leave");
            Assert.Equal((byte?)1, left.Status);
            Assert.Equal(1, left.Version);
            Assert.Empty(left.Plaintext);
        }
    }

    /// <summary>Acceptance (C2): each player's 22004 SDP reaches every other player as 22104 {userId, sdpData},
    /// with the sender's real pf_uid / p2p_uid, on the receiver's own header.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task PlayersMode_NClients_SdpReachesEveryOtherPlayer(int n)
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = n);
        using var match = await ConnectionFlow.AllJoinedAsync(server, n);   // the host's SDP went out here (E0)
        await ConnectionFlow.ExchangeSdpAsync(match);

        // AllJoinedAsync consumed the host's 22104 on each non-host: n - 2 more there, n - 1 on the host. The
        // pushes are then read from Received.
        var pushes = await Task.WhenAll(match.Sessions.Select(async s =>
        {
            var more = s.UserId == match.HostUserId ? n - 1 : n - 2;
            for (var i = 0; i < more; i++)
                await s.ExpectAsync(22104, $"sdp push {i + 1}/{more}");
            return s.Received.Where(r => r.Id == 22104).ToList();
        }));
        // Exactly n - 1: no further 22104 within 1 s.
        await Task.WhenAll(match.Sessions.Select(s => Assert.ThrowsAsync<Xunit.Sdk.XunitException>(
            () => s.ExpectAsync(22104, "no extra sdp push", TimeSpan.FromSeconds(1)))));

        for (var i = 0; i < n; i++)
        {
            var receiver = match.Sessions[i];
            Assert.Equal(n - 1, receiver.Received.Count(r => r.Id == 22104));
            var others = match.Sessions.Where(s => s.UserId != receiver.UserId)
                .Select(s => s.UserId).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(others, pushes[i].Select(p => (string)p.Data["userId"]!).Order(StringComparer.Ordinal).ToArray());
            foreach (var push in pushes[i])
            {
                Assert.Equal(receiver.UserId, push.UserId);   // the push carries the receiver's own header
                var sender = match.Sessions.Single(s => s.UserId == (string)push.Data["userId"]!);
                var sdp = JsonNode.Parse((string)push.Data["sdpData"]!)!;
                Assert.Equal(sender.SteamId.ToString(), (string?)sdp["pf_uid"]);
                Assert.Equal(sender.UserId, (string?)sdp["p2p_uid"]);
            }
        }
    }

    /// <summary>The SDP is forwarded as the exact string, including the live client's duplicate pf_uid keys.</summary>
    [Fact]
    public async Task PlayersMode_SdpIsForwardedVerbatim()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var match = await ConnectionFlow.AllJoinedAsync(server, 2);
        var (a, b) = (match.Sessions[0], match.Sessions[1]);
        var sdpData = "{\"p2p_uid\":\"" + a.UserId + "\",\"pf_uid\":" + a.SteamId + ",\"pf_uid\":\"" + a.SteamId + "\"}";

        await a.SendAsync(22004, new JsonObject { ["connectionRoomId"] = match.BattleRoomId, ["sdpData"] = sdpData });
        await a.ExpectAsync(23004, "sdp update reply");
        var push = await b.ExpectAsync(22104, "sdp push");

        Assert.Equal(a.UserId, (string?)push.Data["userId"]);
        Assert.Equal(sdpData, (string?)push.Data["sdpData"], StringComparer.Ordinal);
    }

    /// <summary>Acceptance (C3): 22002 is the end-of-match report (the member stays, no 22105); 22005 lists every
    /// member who attached, with isBattleFinished true once that member reported.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task PlayersMode_BattleFinish_ReportThenCheckListsEveryPlayer(int n)
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = n);
        using var match = await ConnectionFlow.AllJoinedAsync(server, n);
        await ConnectionFlow.ExchangeSdpAsync(match);
        var host = match.Sessions.Single(s => s.UserId == match.HostUserId);
        var users = match.Sessions.Select(s => s.UserId).Order(StringComparer.Ordinal).ToArray();

        var report = await ConnectionFlow.ReportBattleFinishAsync(host, match);
        Assert.Equal(0, (int?)report.Data["status"]);

        foreach (var list in await Task.WhenAll(match.Sessions.Select(ConnectionFlow.CheckBattleFinishAsync)))
        {
            Assert.Equal(n, list.Count);
            Assert.Equal(users, list.Select(x => x.UserId).Order(StringComparer.Ordinal).ToArray());
            Assert.All(list, x => Assert.Equal(x.UserId == host.UserId, x.Finished));
        }

        var reports = await Task.WhenAll(match.Sessions.Where(s => s != host).Select(s => ConnectionFlow.ReportBattleFinishAsync(s, match)));
        Assert.All(reports, r => Assert.Equal(0, (int?)r.Data["status"]));
        foreach (var list in await Task.WhenAll(match.Sessions.Select(ConnectionFlow.CheckBattleFinishAsync)))
        {
            Assert.Equal(n, list.Count);
            Assert.Equal(users, list.Select(x => x.UserId).Order(StringComparer.Ordinal).ToArray());
            Assert.All(list, x => Assert.True(x.Finished));
        }

        Assert.Equal(n, server.ConnectionRooms.MemberCount);
        // No 22105: the 1 s wait drains anything still in flight into Received.
        await Task.WhenAll(match.Sessions.Select(s => Assert.ThrowsAsync<Xunit.Sdk.XunitException>(
            () => s.ExpectAsync(22105, "no member-left push", TimeSpan.FromSeconds(1)))));
        Assert.All(match.Sessions.Concat(match.Matching), c => Assert.DoesNotContain(c.Received, r => r.Id == 22105));
    }

    /// <summary>The live client closes its matching session after battle/start, so matchmaking forgets the player;
    /// its 22002 and 22005 on the session listener are still answered from the connection room.</summary>
    [Fact]
    public async Task PlayersMode_ReportAfterMatchingSessionClosed_IsAnswered()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var match = await ConnectionFlow.AllJoinedAsync(server, 2);
        var (matchingA, a) = (match.Matching[0], match.Sessions[0]);

        server.Coordinator.StartBattle(a.UserId, a.UserId);
        await matchingA.FinAsync();
        await PollAsync(() => !server.Coordinator.HasConnectionRoom(a.UserId));
        Assert.False(server.Coordinator.HasConnectionRoom(a.UserId));

        var report = await ConnectionFlow.ReportBattleFinishAsync(a, match);
        Assert.Equal(0, (int?)report.Data["status"]);
        var list = await ConnectionFlow.CheckBattleFinishAsync(a);
        Assert.Equal(match.Sessions.Select(s => s.UserId).Order(StringComparer.Ordinal),
            list.Select(x => x.UserId).Order(StringComparer.Ordinal));
        Assert.True(list.Single(x => x.UserId == a.UserId).Finished);
    }

    /// <summary>Every 22000-22099 request is answered: an id the server does not handle gets {status:0} at id + 1000,
    /// and the room keeps working.</summary>
    [Theory]
    [InlineData(22003)]
    [InlineData(22099)]
    public async Task PlayersMode_UnknownConnectionRequest_IsAnswered(int id)
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var match = await ConnectionFlow.AllJoinedAsync(server, 2);
        var host = match.Sessions.Single(s => s.UserId == match.HostUserId);

        await host.SendAsync(id, new JsonObject());
        var reply = await host.ExpectAsync(id + 1000, "unknown request reply");
        Assert.Equal(0, (int?)reply.Data["status"]);

        var list = await ConnectionFlow.CheckBattleFinishAsync(host);
        Assert.Equal(2, list.Count);
    }

    /// <summary>Acceptance (C4, milestone C): the end of a match in the live order (battle/start, matching session
    /// closed, 22002/22005, RoomLeave twice, session closed) leaves no connection room, member, matchmaking player
    /// or battle. The same users then requeue on fresh connections into a new match and one new room; nobody got a
    /// 12116.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task PlayersMode_NClients_FinishTeardownAndRequeue_LeaveNoState(int n)
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = n);
        using var m1 = await ConnectionFlow.AllJoinedAsync(server, n);
        await ConnectionFlow.ExchangeSdpAsync(m1);

        Assert.Equal(0, await ConnectionFlow.FinishAsync(server, m1, closeMatching: _ => true));

        await PollAsync(() => server.ConnectionRooms.RoomCount == 0 && server.ConnectionRooms.MemberCount == 0
            && server.Coordinator.PlayerCount == 0);
        Assert.Equal(0, server.ConnectionRooms.RoomCount);
        Assert.Equal(0, server.ConnectionRooms.MemberCount);
        Assert.Equal(0, server.Coordinator.PlayerCount);
        Assert.Equal(0, server.Coordinator.QueueCount);
        Assert.All(m1.Sessions, s => Assert.False(server.Coordinator.HasActiveBattle(s.UserId)));

        using var m2 = await ConnectionFlow.AllJoinedAsync(server, n);
        Assert.Equal(m1.Sessions.Select(s => s.UserId), m2.Sessions.Select(s => s.UserId));
        Assert.NotEqual(m1.BattleRoomId, m2.BattleRoomId);
        Assert.Equal(1, server.ConnectionRooms.RoomCount);
        Assert.Equal(n, server.ConnectionRooms.MemberCount);
        await AssertNoCancelNotifyAsync(m1.Matching.Concat(m1.Sessions).Concat(m2.Matching).Concat(m2.Sessions));
    }

    /// <summary>The matching sessions stay open through the match: battle/result (CompleteBattle) frees the players,
    /// RoomLeave dissolves the connection room, and the same sessions queue into a new match.</summary>
    [Fact]
    public async Task PlayersMode_MatchingSessionsStayOpen_CompleteBattleCleansUpAndRequeues()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var m = await ConnectionFlow.AllJoinedAsync(server, 2);

        Assert.Equal(2, await ConnectionFlow.FinishAsync(server, m, closeMatching: _ => false));
        Assert.Equal(0, server.Coordinator.PlayerCount);
        await PollAsync(() => server.ConnectionRooms.RoomCount == 0);
        Assert.Equal(0, server.ConnectionRooms.RoomCount);

        await Task.WhenAll(m.Matching.Select((c, i) => CasualFlow.QueueAsync(c, desiredRole: i == 0 ? 10 : 11)));
        foreach (var c in m.Matching)
        {
            var found = await c.ExpectAsync(12105, "match found again", TimeSpan.FromSeconds(15));
            Assert.NotEqual(m.BattleRoomId, (string?)found.Data["battleRoomId"]);
        }
        await AssertNoCancelNotifyAsync(m.Matching.Concat(m.Sessions));
    }

    /// <summary>After a match the game rejoins its own party room by itself: a new matching session sends 12001 with
    /// the old roomId (live run 20261207-022644). The host's room went with its FIN at battle start; a Survivor's old
    /// matching session was still open. Every player must get a full 13001, then queue into a second match.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task PlayersMode_AfterTheMatch_EveryClientRejoinsItsRoomAndQueuesAgain(int n)
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = n);
        using var m = await ConnectionFlow.AllJoinedAsync(server, n);
        var rooms = m.Matching.Select(c => (string)c.Received.First(r => r.Id == 13000).Data["roomId"]!).ToList();
        await ConnectionFlow.FinishAsync(server, m, closeMatching: c => c.UserId == m.HostUserId);

        var again = new List<GameClient>();
        try
        {
            for (var i = 1; i <= n; i++)
                again.Add(await server.ConnectAsync($"again{i}", i));
            await Task.WhenAll(again.Select((c, i) =>
                CasualFlow.QueueAsync(c, desiredRole: i == 0 ? 10 : 11, rejoinRoomId: rooms[i])));

            foreach (var c in again)
            {
                var found = await c.ExpectAsync(12105, "second match found", TimeSpan.FromSeconds(15));
                Assert.NotEqual(m.BattleRoomId, (string?)found.Data["battleRoomId"]);
                Assert.Equal(n, found.Data["roleList"]!.AsArray().Count);
            }
            await AssertNoCancelNotifyAsync(m.Matching.Concat(m.Sessions).Concat(again));
        }
        finally
        {
            foreach (var c in again) c.Dispose();
        }
    }

    /// <summary>A FIN on the session listener detaches only that player from the connection room: the room stays,
    /// matchmaking keeps the match (Review Focus 5), and the others' 22005 lists the player as finished.</summary>
    [Fact]
    public async Task PlayersMode_SessionListenerFin_DetachesOnlyThatPlayer()
    {
        await using var server = await HarnessServer.StartAsync("players", o => o.MatchSize = 2);
        using var match = await ConnectionFlow.AllJoinedAsync(server, 2);
        var (a, b) = (match.Sessions[0], match.Sessions[1]);

        await b.FinAsync();

        await PollAsync(() => server.ConnectionRooms.MemberCount == 1);
        Assert.Equal(1, server.ConnectionRooms.MemberCount);
        Assert.Equal(1, server.ConnectionRooms.RoomCount);
        Assert.True(server.Coordinator.HasConnectionRoom(b.UserId));
        Assert.True(server.Coordinator.HasConnectionRoom(a.UserId));

        var list = await ConnectionFlow.CheckBattleFinishAsync(a);
        Assert.Equal(new[] { a.UserId, b.UserId }.Order(StringComparer.Ordinal),
            list.Select(x => x.UserId).Order(StringComparer.Ordinal));
        Assert.True(list.Single(x => x.UserId == b.UserId).Finished);
        Assert.False(list.Single(x => x.UserId == a.UserId).Finished);
    }

    // No client got a 12116: a 1 s wait on every client at once also drains anything in flight into Received.
    private static async Task AssertNoCancelNotifyAsync(IEnumerable<GameClient> clients)
    {
        var all = clients.ToArray();
        await Task.WhenAll(all.Select(c => Assert.ThrowsAsync<Xunit.Sdk.XunitException>(
            () => c.ExpectAsync(12116, "no cancel notify", TimeSpan.FromSeconds(1)))));
        Assert.All(all, c => Assert.DoesNotContain(c.Received, r => r.Id == 12116));
    }

    /// <summary>A 22000 from a player the server matched with nobody gets the live-accepted single-player answer.</summary>
    [Fact]
    public async Task PlayersMode_ConnectionRequestWithoutMatch_GetsTheSinglePlayerAnswer()
    {
        await using var server = await HarnessServer.StartAsync("players");
        using var session = await server.ConnectSessionAsync("session1", 1);

        await session.SendAsync(22000, new JsonObject { ["connectionRoomId"] = "x" });
        var reply = await session.ExpectAsync(23000, "attach reply");
        Assert.Equal("x-conn", (string?)reply.Data["diarkisRoomId"]);
        var joined = await session.ExpectAsync(22100, "all joined");
        Assert.Equal(session.UserId, (string?)Assert.Single(joined.Data["roomMemberList"]!.AsArray())!["userId"]);
        Assert.Equal(0, server.ConnectionRooms.RoomCount);
    }
}

/// <summary>The casual queue as the game drives it (live order, 2026-11-11).</summary>
internal static class CasualFlow
{
    public static JsonObject CreateBody(GameClient client) => new()
    {
        ["userName"] = client.Name,
        ["userRank"] = 1,
        ["userRivalRank"] = 1,
        ["gameRule"] = 0,
        ["sdpData"] = Sdp(client, ableRematch: false),
    };

    public static string Sdp(GameClient client, bool ableRematch) => new JsonObject
    {
        ["player_level"] = 1,
        ["p2p_room_id"] = string.Empty,
        ["p2p_uid"] = client.UserId,
        ["platform"] = 3,
        ["pf_uid"] = client.SteamId.ToString(),
        ["patroller_name"] = client.Name,
        ["account_name"] = client.Name,
        ["able_rematch"] = ableRematch,
        ["prac_update"] = false,
    }.ToJsonString();

    /// <summary>Create the party room (or rejoin <paramref name="rejoinRoomId"/>, as the game does after a match), ask
    /// for a role, publish SDP, begin matchmaking.</summary>
    public static async Task QueueAsync(
        GameClient client, int desiredRole, bool finAfterMatchFormed = false, string? rejoinRoomId = null)
    {
        var body = CreateBody(client);
        if (rejoinRoomId is not null)
        {
            body.Remove("gameRule");
            body["roomId"] = rejoinRoomId;
            body["roomKey"] = string.Empty;
        }
        await client.SendAsync(rejoinRoomId is null ? 12000 : 12001, body);
        var created = await client.ExpectAsync(rejoinRoomId is null ? 13000 : 13001, "room create or rejoin");
        Assert.Equal(0, (int?)created.Data["status"]);
        // The client's readers of 13000 and 13001 reject a status 0 without these three (13001: sub_140795BB0).
        var roomId = (string?)created.Data["roomId"];
        Assert.False(string.IsNullOrEmpty(roomId), $"[{client.Name}] {created.Id} had no roomId");
        Assert.False(string.IsNullOrEmpty((string?)created.Data["roomKey"]), $"[{client.Name}] {created.Id} had no roomKey");
        Assert.NotNull(created.Data["roomData"]?["gameRule"]);
        if (rejoinRoomId is not null)
            Assert.Equal(rejoinRoomId, roomId);

        await client.SendAsync(12012, new JsonObject { ["desiredRole"] = desiredRole, ["desiredStageId"] = "unselected" });
        await client.ExpectAsync(13012, "role request");
        await client.ExpectAsync(12101, "member list after role request");

        await client.SendAsync(12005, new JsonObject { ["sdpData"] = Sdp(client, ableRematch: true) });
        await client.ExpectAsync(13005, "member data set");
        await client.ExpectAsync(12120, "room can open");

        await client.SendAsync(12017, new JsonObject { ["roomId"] = roomId });
        if (finAfterMatchFormed)
        {
            // 13017 is sent after the match forms at this 12017, so the delayed 12105/12119 are still pending.
            await client.ExpectAsync(13017, "begin matchmaking");
            await client.FinAsync();
            return;
        }
        await client.ExpectAsync(13017, "begin matchmaking");
        await client.ExpectAsync(12118, "room opened");
    }
}

/// <summary>The matching listener (the 12xxx casual room) and the session listener (the 22xxx connection room),
/// each on a free loopback port.</summary>
internal sealed class HarnessServer : IAsyncDisposable
{
    private readonly DiarkisUdpService _service;
    private readonly DiarkisUdpService _sessionService;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(90));

    private HarnessServer(DiarkisUdpService service, DiarkisUdpService sessionService, BreakerOptions options, SessionKeyRegistry registry)
    {
        _service = service;
        _sessionService = sessionService;
        Options = options;
        Registry = registry;
    }

    public BreakerOptions Options { get; }
    public SessionKeyRegistry Registry { get; }
    public MatchmakingCoordinator Coordinator { get; private set; } = null!;
    /// <summary>The session listener's connection rooms (players mode); null in bots mode.</summary>
    public ConnectionRoomCoordinator ConnectionRooms { get; private set; } = null!;

    public static async Task<HarnessServer> StartAsync(string casualMatchmaking, Action<BreakerOptions>? configure = null)
    {
        var options = new BreakerOptions
        {
            UdpHost = "127.0.0.1",
            AdvertisedHost = "127.0.0.1",
            UdpPort = FreeUdpPort(),
            UdpSessionPort = FreeUdpPort(),
            CasualMatchmaking = casualMatchmaking,
        };
        configure?.Invoke(options);
        var registry = new SessionKeyRegistry();
        MatchmakingCoordinator? coordinator = null;
        if (casualMatchmaking == "players")
            coordinator = new MatchmakingCoordinator(Microsoft.Extensions.Options.Options.Create(options));
        var service = new DiarkisUdpService(
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<DiarkisUdpService>.Instance,
            sessionListener: false,
            registry,
            retransmitInterval: null,
            coordinator);
        // As in Program.cs: the session listener gets the connection rooms, never the matchmaking coordinator.
        var connectionRooms = coordinator is null ? null : new ConnectionRoomCoordinator(coordinator);
        var sessionService = new DiarkisUdpService(
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<DiarkisUdpService>.Instance,
            sessionListener: true,
            registry,
            null,
            coordinator: null,
            connectionRooms);
        var server = new HarnessServer(service, sessionService, options, registry)
        {
            Coordinator = coordinator!,
            ConnectionRooms = connectionRooms!,
        };
        await service.StartAsync(server._timeout.Token);
        await sessionService.StartAsync(server._timeout.Token);
        return server;
    }

    // Keys bound to the client's own user id, as get_diarkis_matching_server_info issues them (review I3).
    public Task<GameClient> ConnectAsync(string name, int n) =>
        GameClient.ConnectAsync(name, n, Options.UdpPort, Registry.Create(GameClient.HarnessUserId(n)), _timeout.Token);

    // Client n holding keys that were issued to another user (keyOwner): every game message it sends claims user n.
    public Task<GameClient> ConnectWithKeysOfAsync(string name, int n, int keyOwner) =>
        GameClient.ConnectAsync(name, n, Options.UdpPort, Registry.Create(GameClient.HarnessUserId(keyOwner)), _timeout.Token);

    /// <summary>A client of the session listener (UdpSessionPort), with its own key set, as after
    /// battle/get_connection_server_info.</summary>
    public Task<GameClient> ConnectSessionAsync(string name, int n) =>
        GameClient.ConnectAsync(name, n, Options.UdpSessionPort, Registry.Create(GameClient.HarnessUserId(n)), _timeout.Token);

    public async ValueTask DisposeAsync()
    {
        await _service.StopAsync(CancellationToken.None);
        await _sessionService.StopAsync(CancellationToken.None);
        _timeout.Dispose();
    }

    private static int FreeUdpPort()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    }
}
