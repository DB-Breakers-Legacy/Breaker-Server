using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace BreakerServer.ProtocolTests.Harness;

/// <summary>Players mode after match found (live order, run 20261129-224706): each player connects to the session
/// listener and attaches to the connection room.</summary>
internal static class ConnectionFlow
{
    /// <summary><see cref="AttachAllAsync"/>, then <see cref="PublishHostSdpAsync"/>: every player has its attach
    /// reply and one 22100, each non-host in the order 23001, 22104 (the host's SDP), 22100.</summary>
    public static async Task<HarnessMatch> AllJoinedAsync(HarnessServer server, int n)
    {
        var match = await AttachAllAsync(server, n);
        try
        {
            await PublishHostSdpAsync(match);
            return match;
        }
        catch
        {
            match.Dispose();
            throw;
        }
    }

    /// <summary>The host publishes its SDP (22004 {connectionRoomId: battleRoomId, sdpData}) and gets 23004. Each
    /// non-host then gets 22104 {userId: host} and 22100, after its 23001 (live E0 order, run 20261130-103307); the
    /// 22104 and 22100 are consumed here.</summary>
    public static async Task PublishHostSdpAsync(HarnessMatch match)
    {
        var index = match.Sessions.ToList().FindIndex(s => s.UserId == match.HostUserId);
        var host = match.Sessions[index];
        await host.SendAsync(22004, new JsonObject
        {
            ["connectionRoomId"] = match.BattleRoomId,
            ["sdpData"] = CasualFlow.Sdp(match.Matching[index], ableRematch: true),
        });
        await host.ExpectAsync(23004, "host sdp update reply");
        await Task.WhenAll(match.Sessions.Where(s => s != host).Select(async s =>
        {
            var push = await s.ExpectAsync(22104, "host sdp push");
            Assert.Equal(match.HostUserId, (string?)push.Data["userId"]);
            await s.ExpectAsync(22100, "all joined after the host sdp");
            var received = s.Received.ToList();
            var reply = received.FindIndex(r => r.Id == 23001);
            var sdp = received.FindIndex(r => r.Id == 22104 && (string?)r.Data["userId"] == match.HostUserId);
            var joined = received.FindIndex(r => r.Id == 22100);
            Assert.True(reply >= 0 && reply < sdp && sdp < joined,
                $"[{s.Name}] expected 23001, then the host's 22104, then 22100: {s.Describe()}");
        }));
    }

    /// <summary>n clients queue (client1 wants Raider, the rest Survivor), reach match found, connect to the session
    /// listener and attach at once: the host with 22000 {12105 battleRoomId} (the live host shape), the others
    /// with 22001 {12119 connectionRoomId}. Each gets its reply; the host also gets 22100 (the non-hosts wait for
    /// the host's SDP, <see cref="PublishHostSdpAsync"/>).</summary>
    public static async Task<HarnessMatch> AttachAllAsync(HarnessServer server, int n)
    {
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
                handout.Add(await c.ExpectAsync(12119, "connection room handout", TimeSpan.FromSeconds(5)));

            var battleRoomId = (string)found[0].Data["battleRoomId"]!;
            var connectionRoomId = (string)handout[0].Data["connectionRoomId"]!;
            var hostUserId = found[0].Data["roleList"]!.AsArray()
                .Single(r => (int?)r!["role"] == 10)!["userId"]!.GetValue<string>();

            for (var i = 1; i <= n; i++)
                sessions.Add(await server.ConnectSessionAsync($"session{i}", i));

            await Task.WhenAll(sessions.Select(s => s.UserId == hostUserId
                ? s.SendAsync(22000, new JsonObject { ["connectionRoomId"] = battleRoomId })
                : s.SendAsync(22001, new JsonObject { ["connectionRoomId"] = connectionRoomId })));
            await Task.WhenAll(sessions.Select(async s =>
            {
                await s.ExpectAsync(s.UserId == hostUserId ? 23000 : 23001, "attach reply");
                if (s.UserId == hostUserId)
                    await s.ExpectAsync(22100, "all joined (host)");
            }));

            return new HarnessMatch(matching, sessions, battleRoomId, connectionRoomId, hostUserId);
        }
        catch
        {
            foreach (var c in matching.Concat(sessions)) c.Dispose();
            throw;
        }
    }

    /// <summary>Every non-host publishes its SDP (the host did in <see cref="AllJoinedAsync"/>): 22004
    /// {connectionRoomId: battleRoomId, sdpData} with the SDP of the same player's matching client, and gets 23004.</summary>
    public static Task ExchangeSdpAsync(HarnessMatch match) =>
        Task.WhenAll(match.Sessions.Select((s, i) => (s, i)).Where(x => x.s.UserId != match.HostUserId).Select(async x =>
        {
            var (s, i) = x;
            await s.SendAsync(22004, new JsonObject
            {
                ["connectionRoomId"] = match.BattleRoomId,
                ["sdpData"] = CasualFlow.Sdp(match.Matching[i], ableRematch: true),
            });
            await s.ExpectAsync(23004, "sdp update reply");
        }));

    /// <summary>The end of a match, in the live order; returns how many CompleteBattle calls step 3 made.
    /// 1. battle/start for each user (C0 tested the HTTP mapping); with <paramref name="closeMatching"/> its matching
    ///    client then closes (FIN), as the live client did (run 20261129-224706). Without it the matching session stays
    ///    open, as during a 7-minute match.
    /// 2. Every session reports 22002, then every session checks 22005: all n finished.
    /// 3. battle/result: CompleteBattle when the user still has an active battle (as ApiEndpoints does).
    /// 4. Every session sends RoomLeave (cmd 102, version 1) twice, with the live bodies; both are answered status 1.
    /// 5. Every session closes (FIN).</summary>
    public static async Task<int> FinishAsync(HarnessServer server, HarnessMatch match, bool closeMatching)
    {
        for (var i = 0; i < match.Sessions.Count; i++)
        {
            server.Coordinator.StartBattle(match.Sessions[i].UserId, match.HostUserId);
            if (closeMatching)
                await match.Matching[i].FinAsync();
        }
        if (closeMatching)
        {
            for (var i = 0; i < 40 && server.Coordinator.PlayerCount != 0; i++)
                await Task.Delay(50);
        }

        await Task.WhenAll(match.Sessions.Select(s => ReportBattleFinishAsync(s, match)));
        foreach (var list in await Task.WhenAll(match.Sessions.Select(CheckBattleFinishAsync)))
        {
            Assert.Equal(match.Sessions.Count, list.Count);
            Assert.All(list, x => Assert.True(x.Finished, $"{x.UserId} not finished"));
        }

        var completed = 0;
        foreach (var s in match.Sessions)
        {
            if (server.Coordinator.HasActiveBattle(s.UserId))
            {
                server.Coordinator.CompleteBattle(s.UserId);
                completed++;
            }
        }

        await Task.WhenAll(match.Sessions.Select(async s =>
        {
            byte[][] bodies =
            [
                Encoding.ASCII.GetBytes(match.BattleRoomId + "-conn" + s.UserId),
                Encoding.ASCII.GetBytes(s.UserId),
            ];
            foreach (var body in bodies)
            {
                await s.SendRoomCommandAsync(102, 1, body);
                var left = await s.ExpectRoomCommandAsync(102, "room leave");
                Assert.Equal((byte?)1, left.Status);
                Assert.Equal(1, left.Version);
                Assert.Empty(left.Plaintext);
            }
        }));

        foreach (var s in match.Sessions)
            await s.FinAsync();
        return completed;
    }

    // 22002 ProtocolRequestCasualReportBattleFinish with the SDK header's key spelling (usertList); returns 23002.
    public static async Task<GameReply> ReportBattleFinishAsync(GameClient session, HarnessMatch match)
    {
        await session.SendAsync(22002, new JsonObject
        {
            ["roomId"] = match.BattleRoomId + "-conn",
            ["usertList"] = new JsonArray(),
        });
        return await session.ExpectAsync(23002, "battle finish report");
    }

    // 22005 CheckBattleFinish {}: returns the 23005 userList as (userId, isBattleFinished).
    public static async Task<List<(string UserId, bool Finished)>> CheckBattleFinishAsync(GameClient session)
    {
        await session.SendAsync(22005, new JsonObject());
        var reply = await session.ExpectAsync(23005, "check battle finish");
        Assert.Equal(0, (int?)reply.Data["status"]);
        Assert.True(reply.Data["userList"] is JsonArray, $"[{session.Name}] 23005 has no userList: {reply.Data.ToJsonString()}");
        return reply.Data["userList"]!.AsArray()
            .Select(x => ((string)x!["userId"]!, x["isBattleFinished"]!.GetValue<bool>()))
            .ToList();
    }
}

/// <summary>One match after all joined. <c>Matching[i]</c> and <c>Sessions[i]</c> are user <c>HarnessUserId(i + 1)</c>.</summary>
internal sealed record HarnessMatch(
    IReadOnlyList<GameClient> Matching,
    IReadOnlyList<GameClient> Sessions,
    string BattleRoomId,
    string ConnectionRoomId,
    string HostUserId) : IDisposable
{
    public void Dispose()
    {
        foreach (var client in Matching.Concat(Sessions))
            client.Dispose();
    }
}
