using System.Buffers.Binary;
using System.Net;
using BreakerServer.Infrastructure;
using MessagePack;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace BreakerServer.ProtocolTests;

public sealed class ApiIntegrationTests : IClassFixture<BreakerApiFactory>
{
    private const long UserId = 76561198000000001;
    private readonly BreakerApiFactory _factory;
    private readonly HttpClient _client;

    public ApiIntegrationTests(BreakerApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task NumericIdentityCannotReadAnotherAccount()
    {
        using var response = await Post(
            "/dbtb-prd/025348/api/gamecurrency/get_owned",
            AuthenticatedBody(UserId.ToString()));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task LocalTicketAuthenticatesOnlyItsOwnUserAndOpensAccount()
    {
        var token = await Authenticate(UserId, UserId);
        using var response = await Post(
            "/dbtb-prd/025348/api/gamecurrency/get_owned",
            AuthenticatedBody(token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task BattleDataVersionMatchesTheVersionReadReturns()
    {
        var token = await Authenticate(UserId, UserId);
        using var version = await Post("/dbtb-prd/025348/api/adjustment_data_manage/get_version", AuthenticatedBody(token));
        using var read = await Post("/dbtb-prd/025348/api/adjustment_data_manage/read", AuthenticatedBody(token));
        var v = ObjectTree.List(ObjectTree.List(await ReadResponse(version))[1]);
        var r = ObjectTree.List(ObjectTree.List(await ReadResponse(read))[1]);

        Assert.Equal(HttpStatusCode.OK, version.StatusCode);
        Assert.Equal(0, ObjectTree.Int32(v[0]));
        Assert.Equal(ObjectTree.Int32(r[1]), ObjectTree.Int32(v[1]));
    }

    [Fact]
    public async Task PracticeStartReturnsStatusAndBattleId()
    {
        var token = await Authenticate(UserId, UserId);
        object[] body = [new Dictionary<string, object?> { ["userId"] = token }, new List<object?> { new List<object?> { token } }];
        using var response = await Post("/dbtb-prd/025348/api/battle/practice_start", body);
        var reply = ObjectTree.List(ObjectTree.List(await ReadResponse(response))[1]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, ObjectTree.Int32(reply[0]));
        Assert.StartsWith(token, ObjectTree.Text(reply[1]));
    }

    [Fact]
    public async Task SelectableStageReturnsStatusAndList()
    {
        var token = await Authenticate(UserId, UserId);
        using var response = await Post("/dbtb-prd/025348/api/season/get_selectable_stage", AuthenticatedBody(token));
        var body = ObjectTree.List(ObjectTree.List(await ReadResponse(response))[1]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, ObjectTree.Int32(body[0]));
        // The client keeps only entries whose first string is all digits (Join step 17, sub_140816D90).
        Assert.All(ObjectTree.List(body[1]), entry =>
            Assert.True(ObjectTree.Text(ObjectTree.List(entry, 2)[0]).All(char.IsAsciiDigit)));
    }

    [Fact]
    public async Task SameAccountGetsTheSameUserIdAtEveryLogin()
    {
        var first = await Authenticate(UserId, UserId);
        var second = await Authenticate(UserId, UserId);

        Assert.Equal(first, second);
        Assert.NotEqual(UserId.ToString(), first);
    }

    [Fact]
    public async Task MismatchedLocalTicketIsRejected()
    {
        using var response = await Post("/025348/api/user/auth", AuthBody(UserId, UserId + 1));
        var body = await ReadResponse(response);
        var result = ObjectTree.List(body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, ObjectTree.Int32(ObjectTree.List(result[1])[0]));
    }

    [Fact]
    public async Task OpaqueHexIsNotAcceptedAsATicket()
    {
        using var response = await Post(
            "/025348/api/user/auth",
            new object?[] { new Dictionary<string, object?>(), new object?[] { UserId, "AA", 0 } });
        var body = ObjectTree.List(await ReadResponse(response));

        Assert.Equal(1, ObjectTree.Int32(ObjectTree.List(body[1])[0]));
    }

    [Theory]
    [InlineData("/025348/api/user/auth")]
    [InlineData("/dbtb-prd/025348/api/battle/start")]
    [InlineData("/dbtb-prd/025348/api/transball/unlock_spattack")]
    public async Task MalformedMessagePackReturnsBadRequest(string path)
    {
        using var response = await PostBytes(path, new byte[] { 0, 1, 2, 3 });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task EmptyRivalTrainingRowReturnsBadRequest()
    {
        var token = await Authenticate(UserId, UserId);
        using var response = await Post(
            "/dbtb-prd/025348/api/rival/training",
            new object?[]
            {
                new Dictionary<string, object?> { ["userId"] = token },
                new object?[] { new object?[] { Array.Empty<object?>() } }
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // Official reply for args [[[30810, 10]]] was [0, [[30810, 10, 1]], 0]; the level is then kept in
    // character/get part 3 as [skillId, level, flag, date] (flag 1 = trained).
    [Fact]
    public async Task SkillTrainingRepliesLikeOfficialAndSavesTheLevel()
    {
        const long trainer = 76561198000000002;
        var token = await Authenticate(trainer, trainer);
        using var response = await Post(
            "/dbtb-prd/025348/api/skill/training",
            new object?[]
            {
                new Dictionary<string, object?> { ["userId"] = token },
                new object?[] { new object?[] { new object?[] { 30810, 10 } } }
            });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reply = ObjectTree.List(ObjectTree.List(await ReadResponse(response))[1]);
        Assert.Equal(3, reply.Count);
        Assert.Equal(0, ObjectTree.Int32(reply[0]));
        var row = ObjectTree.List(ObjectTree.List(reply[1]).Single());
        Assert.Equal(new[] { 30810, 10, 1 }, row.Select(ObjectTree.Int32).ToArray());
        Assert.Equal(0, ObjectTree.Int32(reply[2]));

        using var characters = await Post("/dbtb-prd/025348/api/character/get", AuthenticatedBody(token));
        var skills = ObjectTree.List(ObjectTree.List(ObjectTree.List(await ReadResponse(characters))[1])[3]);
        var saved = skills.Select(v => ObjectTree.List(v)).Single(x => ObjectTree.Int32(x[0]) == 30810);
        Assert.Equal(10, ObjectTree.Int32(saved[1]));
        Assert.Equal(1, ObjectTree.Int32(saved[2]));
    }

    // Raider 300 starts with 6 skills. `rows.Select(ObjectTree.List)` passed each item's position as the
    // minimum size, so the 4th two-value skill entry threw and skill reset answered 400 for every Raider.
    [Fact]
    public async Task RaiderSkillResetWorksForRaiderWithManySkills()
    {
        const long resetter = 76561198000000003;
        var token = await Authenticate(resetter, resetter);
        using var response = await Post(
            "/dbtb-prd/025348/api/rival/skill_reset",
            new object?[]
            {
                new Dictionary<string, object?> { ["userId"] = token },
                new object?[] { 300 }
            });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reply = ObjectTree.List(ObjectTree.List(await ReadResponse(response))[1]);
        Assert.Equal(0, ObjectTree.Int32(reply[0]));
        Assert.Equal(300, ObjectTree.Int32(ObjectTree.List(reply[1])[0]));
    }

    // Routes added from the official checklist (2026-11-12): each answers OK with the official layout.
    [Theory]
    [InlineData("regularly_run/regularly_maintenance_check", 1)]
    [InlineData("user/update_orientation_step", 1)]
    [InlineData("report/report", 1)]
    [InlineData("commonpurchase/get_catalog", 2)]
    [InlineData("commonpurchase/get_fund_settlement_text", 2)]
    [InlineData("costume/get_list", 2)]
    [InlineData("transball/get_list", 2)]
    [InlineData("battle/orientation_start", 2)]
    [InlineData("battle/orientation_result", 4)]
    [InlineData("episode/earn_episode_reward", 1)]
    [InlineData("commonpurchase/complete_purchase", 1)]
    [InlineData("commonpurchase/cancel_purchase", 1)]
    [InlineData("bnid_client/erase", 1)]
    [InlineData("emotion/get_list", 2)]
    [InlineData("stamp/get_list", 2)]
    [InlineData("intro_demo/get_list", 2)]
    [InlineData("victorypose/get_list", 2)]
    [InlineData("vehicleskin/get_list", 2)]
    [InlineData("noncombat_chara_skin/get_list", 2)]
    [InlineData("skill/get_skill_list", 4)]
    [InlineData("friend/get_platform_friend", 3)]
    [InlineData("friend_code/create_friend_code", 4)]
    [InlineData("lootbox/get_transball_list", 2)]
    [InlineData("lootbox/get_transball_probability", 4)]
    [InlineData("lootbox/run_transball", 5)]
    [InlineData("lootbox/user_ticket_list", 2)]
    [InlineData("serial_code/get_serial_code_item", 2)]
    [InlineData("season/get_dragon_pass_info", 7)]
    [InlineData("season/tier_up_using_tp", 5)]
    [InlineData("event_tier/get_event_tier_info", 13)]
    [InlineData("event_tier/earn_tier_reward", 2)]
    [InlineData("commonpurchase/start_purchase", 2)]
    [InlineData("bnid_client/check_status", 2)]
    [InlineData("bnid_client/entry", 2)]
    [InlineData("leaderboard/get_leaderboard", 9)]
    [InlineData("leaderboard/get_leaderboard_group_list", 2)]
    public async Task OfficialChecklistRoutesAnswerWithOfficialLayout(string path, int values)
    {
        const long player = 76561198000000004;
        var token = await Authenticate(player, player);
        using var response = await Post("/dbtb-prd/025348/api/" + path, AuthenticatedBody(token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reply = ObjectTree.List(ObjectTree.List(await ReadResponse(response))[1]);
        Assert.Equal(values, reply.Count);
        Assert.Equal(0, ObjectTree.Int32(reply[0]));
    }

    [Fact]
    public async Task ItemListRoutesReturnTheMatchingItemPart()
    {
        const long player = 76561198000000006;
        var token = await Authenticate(player, player);
        using var items = await Post("/dbtb-prd/025348/api/character/get_item", AuthenticatedBody(token));
        var parts = ObjectTree.List(ObjectTree.List(await ReadResponse(items))[1], 7);

        foreach (var (path, part) in new[] { ("emotion/get_list", 2), ("stamp/get_list", 3), ("vehicleskin/get_list", 6) })
        {
            using var response = await Post("/dbtb-prd/025348/api/" + path, AuthenticatedBody(token));
            var reply = ObjectTree.List(ObjectTree.List(await ReadResponse(response))[1], 2);
            Assert.Equal(ObjectTree.ToJson(parts[part]), ObjectTree.ToJson(reply[1]));
        }
    }

    [Fact]
    public async Task ClaimedDragonPassRewardShowsInPassInfo()
    {
        const long player = 76561198000000007;
        var token = await Authenticate(player, player);
        using var claim = await Post(
            "/dbtb-prd/025348/api/season/earn_dragon_pass_reward",
            new object?[] { new Dictionary<string, object?> { ["userId"] = token }, new object?[] { 1, 1 } });
        var reward = ObjectTree.List(ObjectTree.List(ObjectTree.List(ObjectTree.List(await ReadResponse(claim))[1], 2)[1]).Single(), 2);
        Assert.Equal(1, ObjectTree.Int32(reward[0]));
        Assert.NotEmpty(ObjectTree.List(reward[1]));

        using var info = await Post("/dbtb-prd/025348/api/season/get_dragon_pass_info", AuthenticatedBody(token));
        var tiers = ObjectTree.List(ObjectTree.List(ObjectTree.List(await ReadResponse(info))[1], 7)[3]);
        var first = ObjectTree.List(tiers.Single(t => ObjectTree.Int32(ObjectTree.List(t)[0]) == 1));
        Assert.Equal(1, ObjectTree.Int32(first[1]));
    }

    [Fact]
    public async Task TutorialStageTwoCarriesTheRaiderEntry()
    {
        const long player = 76561198000000005;
        var token = await Authenticate(player, player);
        using var response = await Post(
            "/dbtb-prd/025348/api/battle/orientation_result",
            new object?[]
            {
                new Dictionary<string, object?> { ["userId"] = token },
                new object?[] { "x_20261016014327", 2, "proof" }
            });
        var reply = ObjectTree.List(ObjectTree.List(await ReadResponse(response))[1]);
        var raider = ObjectTree.List(ObjectTree.List(reply[3]).Single());
        Assert.Equal(100, ObjectTree.Int32(raider[0]));
    }

    [Fact]
    public void RequestBodyLimitIsEnforcedByKestrel() =>
        Assert.Equal(
            MessagePackHttp.MaxBodyBytes,
            _factory.Services.GetRequiredService<IOptions<KestrelServerOptions>>()
                .Value.Limits.MaxRequestBodySize);

    [Fact]
    public async Task CapturedPrefixRouteMapsToExistingHandlers()
    {
        using var response = await Post(
            "/dbtb-prd/LALALALALA/025348/api/news/get_2d_ui_news_list",
            new object?[] { new Dictionary<string, object?>(), Array.Empty<object?>() });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(await ReadResponse(response));
    }

    [Fact]
    public async Task QueueVersionAndSelectableStagesMatchCapturedResponses()
    {
        using var versionResponse = await Post(
            "/dbtb-prd/LALALALALA/025348/api/adjustment_data_manage/get_version",
            new object?[] { new Dictionary<string, object?>(), Array.Empty<object?>() });
        var versionBody = ObjectTree.List(await ReadResponse(versionResponse));
        Assert.Equal(2, ObjectTree.Int32(ObjectTree.List(versionBody[1])[1]));

        using var stageResponse = await Post(
            "/dbtb-prd/LALALALALA/025348/api/season/get_selectable_stage",
            new object?[] { new Dictionary<string, object?>(), Array.Empty<object?>() });
        var stageBody = ObjectTree.List(await ReadResponse(stageResponse));
        var stages = ObjectTree.List(ObjectTree.List(stageBody[1])[1], 7);
        var ids = stages.Select(row => ObjectTree.Text(ObjectTree.List(row, 2)[0])).ToArray();
        Assert.Equal(["1000", "1100", "1110", "1200", "1300", "1400", "1500"], ids);
    }

    [Fact]
    public async Task MatchingHandoutsIssueFreshRegisteredKeysInWireOrder()
    {
        var first = await ReadMatchingHandout();
        var second = await ReadMatchingHandout();

        Assert.NotEqual(first, second);
        var registry = _factory.Services.GetRequiredService<BreakerServer.Services.SessionKeyRegistry>();
        var sid = Convert.FromHexString(first[2]);
        Assert.True(registry.TryResolve(sid, out var keys));
        Assert.Equal(first[2], Convert.ToHexString(keys!.Sid).ToLowerInvariant());
        Assert.Equal(first[3], Convert.ToHexString(keys.Key).ToLowerInvariant());
        Assert.Equal(first[4], Convert.ToHexString(keys.Iv).ToLowerInvariant());
        Assert.Equal(first[5], Convert.ToHexString(keys.Mac).ToLowerInvariant());
    }

    [Fact]
    public async Task MatchingHandout_BindsTheKeysToTheCallersToken()
    {
        // Review I3: the UDP listener rejects game messages claiming a user other than the one the keys went to.
        var token = await Authenticate(UserId, UserId);
        var bound = await ReadMatchingHandout(token);
        var unbound = await ReadMatchingHandout();

        var registry = _factory.Services.GetRequiredService<BreakerServer.Services.SessionKeyRegistry>();
        Assert.Equal(token, registry.BoundUser(bound[2]));
        Assert.Null(registry.BoundUser(unbound[2]));
    }

    private async Task<string[]> ReadMatchingHandout(string? token = null)
    {
        var metadata = token is null ? new Dictionary<string, object?>() : new Dictionary<string, object?> { ["userId"] = token };
        using var response = await Post(
            "/dbtb-prd/LALALALALA/025348/api/battle/get_diarkis_matching_server_info",
            new object?[] { metadata, Array.Empty<object?>() });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = ObjectTree.List(await ReadResponse(response));
        var handout = ObjectTree.List(ObjectTree.List(body[1])[1], 6);
        return handout.Select(ObjectTree.Text).ToArray();
    }

    // Practice and bot matches are not assembled by MatchmakingCoordinator: their connection handout, battle
    // start and result must still work (they point at the session listener, as before real-player matching).
    [Fact]
    public async Task PracticeAndBotMatchesWorkWithoutACoordinatorBattle()
    {
        var token = await Authenticate(76561198000000102, 76561198000000102);
        using var handout = await Post("/dbtb-prd/025348/api/battle/get_connection_server_info", AuthenticatedBody(token));
        Assert.Equal(HttpStatusCode.OK, handout.StatusCode);
        var server = ObjectTree.List(ObjectTree.List(ObjectTree.List(await ReadResponse(handout))[1])[1], 6);
        var options = _factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BreakerServer.Configuration.BreakerOptions>>().Value;
        Assert.Equal(options.UdpSessionPort, ObjectTree.Int32(server[1]));

        foreach (var route in new[] { "/battle/consume_priority_point", "/battle/get_battle_member_result_list", "/battle/result" })
        {
            using var response = await Post($"/dbtb-prd/025348/api{route}", AuthenticatedBody(token));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task ConnectionHandoutRequiresAssembledBattleBinding()
    {
        // The authenticated player queues under its login token, as the live client does (CSMS header userId).
        var token = await Authenticate(UserId, UserId);
        var coordinator = _factory.Services.GetRequiredService<BreakerServer.Services.MatchmakingCoordinator>();
        for (var index = 1; index <= 8; index++)
        {
            var userId = index == 1 ? token : $"10000000000000000{index}";
            var created = coordinator.Handle(new BreakerServer.Protocol.Diarkis.CsmsPacket(
                userId, 3, 12000, "025348", "{\"gameRule\":0}", false));
            var roomId = System.Text.Json.JsonDocument.Parse(created[0].Data)
                .RootElement.GetProperty("roomId").GetString()!;
            coordinator.Handle(new BreakerServer.Protocol.Diarkis.CsmsPacket(
                userId, 3, 12017, "025348",
                System.Text.Json.JsonSerializer.Serialize(new { roomId }), false));
        }
        Assert.True(coordinator.HasConnectionRoom(token));

        using var response = await Post(
            "/dbtb-prd/LALALALALA/025348/api/battle/get_connection_server_info",
            AuthenticatedBody(token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = ObjectTree.List(await ReadResponse(response));
        var result = ObjectTree.List(body[1]);
        Assert.Equal(0, ObjectTree.Int32(result[0]));
        var handout = ObjectTree.List(result[1], 6);
        Assert.True(ObjectTree.Int32(handout[1]) > 0);
        Assert.Equal(32, ObjectTree.Text(handout[2]).Length);
    }

    [Fact]
    public async Task QueueBattleResultAndRequeueUseSharedLifecycleState()
    {
        var token = await Authenticate(UserId, UserId);
        var queueRoutes = new[]
        {
            "/battle/waittime_preview",
            "/battle/pre_matching_connection",
            "/adjustment_data_manage/get_version",
            "/battle/save_matching_cache",
            "/season/get_selectable_stage"
        };
        foreach (var route in queueRoutes)
        {
            using var response = await Post($"/dbtb-prd/LALALALALA/025348/api{route}", AuthenticatedBody(token));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var coordinator = _factory.Services.GetRequiredService<BreakerServer.Services.MatchmakingCoordinator>();
        for (var index = 1; index <= 8; index++)
        {
            var userId = index == 1 ? token : $"10000000000000000{index}";
            var created = coordinator.Handle(new BreakerServer.Protocol.Diarkis.CsmsPacket(
                userId, 3, 12000, "025348", "{\"gameRule\":0}", false));
            var roomId = System.Text.Json.JsonDocument.Parse(created[0].Data)
                .RootElement.GetProperty("roomId").GetString()!;
            coordinator.Handle(new BreakerServer.Protocol.Diarkis.CsmsPacket(
                userId, 3, 12017, "025348",
                System.Text.Json.JsonSerializer.Serialize(new { roomId }), false));
        }

        using var started = await Post(
            "/dbtb-prd/LALALALALA/025348/api/battle/start",
            new object?[]
            {
                new Dictionary<string, object?> { ["userId"] = token },
                new object?[] { 0, new object?[] { "leader" } }
            });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var startedBody = ObjectTree.List(await ReadResponse(started));
        Assert.StartsWith("leader_", ObjectTree.Text(ObjectTree.List(startedBody[1])[1]));

        foreach (var route in new[] { "/battle/consume_priority_point", "/battle/get_battle_member_result_list" })
        {
            using var response = await Post($"/dbtb-prd/LALALALALA/025348/api{route}", AuthenticatedBody(token));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var result = await Post("/dbtb-prd/LALALALALA/025348/api/battle/result", AuthenticatedBody(token));
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Throws<InvalidDataException>(() => coordinator.GetConnectionBinding(token));

        var requeue = coordinator.Handle(new BreakerServer.Protocol.Diarkis.CsmsPacket(
            token, 3, 12000, "025348", "{\"gameRule\":0}", false));
        Assert.Equal(13000U, requeue.Last().SubId);
    }

    // Live clients queue under their login token (CSMS header userId, also the userId in role lists) and send
    // the same token as the HTTP userId. The battle API must reach the coordinator under that token, for the
    // calling account only (C0). Own fixture: MatchSize 2, and no players left over from other tests.
    [Fact]
    public async Task BattleStartAndResult_UseTheQueueIdentity()
    {
        using var factory = new TwoPlayerMatchApiFactory();
        using var client = factory.CreateClient();
        var coordinator = factory.Services.GetRequiredService<BreakerServer.Services.MatchmakingCoordinator>();
        var tokenA = await Authenticate(76561198000000301, 76561198000000301, client);
        var tokenB = await Authenticate(76561198000000302, 76561198000000302, client);
        QueueCasual(coordinator, tokenA);
        QueueCasual(coordinator, tokenB);
        Assert.True(coordinator.HasConnectionRoom(tokenA));
        Assert.True(coordinator.HasConnectionRoom(tokenB));

        using var started = await Post(
            "/dbtb-prd/LALALALALA/025348/api/battle/start",
            new object?[]
            {
                new Dictionary<string, object?> { ["userId"] = tokenA },
                new object?[] { 0, new object?[] { "leader" } }
            },
            client);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        // Only the host sends battle/start (live run 20261207-022644): it starts the battle for every member.
        Assert.True(coordinator.HasActiveBattle(tokenA));
        Assert.True(coordinator.HasActiveBattle(tokenB));

        using var result = await Post(
            "/dbtb-prd/LALALALALA/025348/api/battle/result", AuthenticatedBody(tokenA), client);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.False(coordinator.HasActiveBattle(tokenA));
        Assert.False(coordinator.HasConnectionRoom(tokenA));
        Assert.True(coordinator.HasActiveBattle(tokenB));
    }

    // Field 6 is the player's own score list. The game shows INVALID BATTLE when it is empty or holds only
    // "category_zero_reward" (sub_14043C1E0, read at reply +0x1E8; live run 20261207-022644).
    [Fact]
    public async Task BattleResult_HasAScoreCategory_SoTheGameAcceptsTheBattle()
    {
        var token = await Authenticate(76561198000000303, 76561198000000303);
        using var response = await Post("/dbtb-prd/025348/api/battle/result", AuthenticatedBody(token));
        var reply = ObjectTree.List(ObjectTree.List(await ReadResponse(response))[1], 11);

        var names = ObjectTree.List(reply[6]).Select(x => ObjectTree.Text(ObjectTree.List(x, 2)[0])).ToArray();
        Assert.Contains(names, x => x.Length > 0 && x != "category_zero_reward");
    }

    // Official shape: [0, [[userId, 0, 0, [[category, points], ...]], ...]], one entry per member, and
    // [userId, -1, -1, []] until that member's battle/result arrived (the game then asks again). The host's matching
    // session is closed by then (live), so the list must not depend on the caller's matchmaking state.
    [Fact]
    public async Task MemberResults_ListEveryMember_AndFillInAsResultsArrive()
    {
        using var factory = new TwoPlayerMatchApiFactory();
        using var client = factory.CreateClient();
        var coordinator = factory.Services.GetRequiredService<BreakerServer.Services.MatchmakingCoordinator>();
        var host = await Authenticate(76561198000000304, 76561198000000304, client);
        var survivor = await Authenticate(76561198000000305, 76561198000000305, client);
        var outsider = await Authenticate(76561198000000306, 76561198000000306, client);
        QueueCasual(coordinator, host);
        QueueCasual(coordinator, survivor);

        using var started = await Post("/dbtb-prd/025348/api/battle/start",
            Body(host, 0, new object?[] { host, survivor }), client);
        var battleId = ObjectTree.Text(ObjectTree.List(ObjectTree.List(await ReadResponse(started))[1])[1]);
        coordinator.RemoveSession(host);

        using var survivorResult = await Post("/dbtb-prd/025348/api/battle/result", Body(survivor, battleId, 0, 0, 2), client);
        Assert.Equal(HttpStatusCode.OK, survivorResult.StatusCode);
        Assert.Equal([(host, -1, 0), (survivor, 0, 1)], await Results(host));
        Assert.Equal([(host, -1, 0), (survivor, 0, 1)], await Results(survivor));

        using var hostResult = await Post("/dbtb-prd/025348/api/battle/result", Body(host, battleId, 1, 100, 2), client);
        Assert.Equal(HttpStatusCode.OK, hostResult.StatusCode);
        Assert.Equal([(host, 0, 1), (survivor, 0, 1)], await Results(survivor));

        // The ids are login tokens: only members of the battle get them.
        Assert.Empty(await Results(outsider));

        static object?[] Body(string token, params object?[] args) =>
            [new Dictionary<string, object?> { ["userId"] = token }, args];

        async Task<(string UserId, int State, int Categories)[]> Results(string token)
        {
            using var response = await Post("/dbtb-prd/025348/api/battle/get_battle_member_result_list", Body(token, battleId), client);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var reply = ObjectTree.List(ObjectTree.List(await ReadResponse(response))[1], 2);
            Assert.Equal(0, ObjectTree.Int32(reply[0]));
            return ObjectTree.List(reply[1]).Select(x => ObjectTree.List(x, 4))
                .Select(x => (ObjectTree.Text(x[0]), ObjectTree.Int32(x[1]), ObjectTree.List(x[3]).Count))
                .ToArray();
        }
    }

    // 12000 (create a party room) then 12017 (begin matchmaking), as the client sends them.
    private static void QueueCasual(BreakerServer.Services.MatchmakingCoordinator coordinator, string userId)
    {
        var created = coordinator.Handle(new BreakerServer.Protocol.Diarkis.CsmsPacket(
            userId, 3, 12000, "025348", "{\"gameRule\":0}", false));
        var roomId = System.Text.Json.JsonDocument.Parse(created[0].Data)
            .RootElement.GetProperty("roomId").GetString()!;
        coordinator.Handle(new BreakerServer.Protocol.Diarkis.CsmsPacket(
            userId, 3, 12017, "025348", System.Text.Json.JsonSerializer.Serialize(new { roomId }), false));
    }

    private sealed class TwoPlayerMatchApiFactory : BreakerApiFactory
    {
        public byte[] BattleResultKey { get; } = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);

        protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings() =>
            [new("Breaker:MatchSize", "2"), new("Breaker:BattleResultKey", Convert.ToHexString(BattleResultKey))];
    }

    // Each player's own points: in the answer to their battle/result and in the list every member gets.
    [Fact]
    public async Task BattleResult_ScoresEachPlayerFromTheirOwnCounts()
    {
        using var factory = new TwoPlayerMatchApiFactory();
        using var client = factory.CreateClient();
        var coordinator = factory.Services.GetRequiredService<BreakerServer.Services.MatchmakingCoordinator>();
        var host = await Authenticate(76561198000000307, 76561198000000307, client);
        var survivor = await Authenticate(76561198000000308, 76561198000000308, client);
        QueueCasual(coordinator, host);
        QueueCasual(coordinator, survivor);
        using var started = await Post("/dbtb-prd/025348/api/battle/start",
            Body(host, 0, new object?[] { host, survivor }), client);
        var battleId = ObjectTree.Text(ObjectTree.List(ObjectTree.List(await ReadResponse(started))[1])[1]);

        const string raiderScores = "category_result=200 category_civilian=70 category_evolution=50 category_move=3 category_survivor=0";
        const string survivorScores = "category_result=50 category_set_key=200 category_move=30 category_alive=0 category_recovery=0";
        Assert.Equal(raiderScores, await Send(host, 1, 100,
            """{"result_raider_win":1,"result_absorb_civilian":2,"result_raider_level":1,"result_distance":100}"""));
        Assert.Equal(survivorScores, await Send(survivor, 0, 0,
            """{"result_survivor_lose":1,"result_set_launch_key":2,"result_distance":1000}"""));

        using var response = await Post("/dbtb-prd/025348/api/battle/get_battle_member_result_list", Body(survivor, battleId), client);
        var members = ObjectTree.List(ObjectTree.List(ObjectTree.List(await ReadResponse(response))[1], 2)[1])
            .Select(x => ObjectTree.List(x, 4)).Select(x => (ObjectTree.Text(x[0]), Text(x[3]))).ToArray();
        Assert.Equal([(host, raiderScores), (survivor, survivorScores)], members);

        static object?[] Body(string token, params object?[] args) =>
            [new Dictionary<string, object?> { ["userId"] = token }, args];

        static string Text(object? list) => string.Join(' ', ObjectTree.List(list).Select(x => ObjectTree.List(x, 2))
            .Select(x => $"{ObjectTree.Text(x[0])}={ObjectTree.Int32(x[1])}"));

        async Task<string> Send(string token, int role, int raiderId, string counts)
        {
            using var result = await Post("/dbtb-prd/025348/api/battle/result",
                Body(token, battleId, role, raiderId, 2, BattleScoreTests.Encrypt(counts, factory.BattleResultKey)), client);
            return Text(ObjectTree.List(ObjectTree.List(await ReadResponse(result))[1], 11)[6]);
        }
    }

    [Fact]
    public async Task MessageInfoRequiresAuthenticationAndKnownMessage()
    {
        using var anonymous = await Post(
            "/dbtb-prd/025348/api/message/get_message_info",
            new object?[] { new Dictionary<string, object?>(), new object?[] { 0, 0, "missing" } });
        Assert.Equal(HttpStatusCode.BadRequest, anonymous.StatusCode);

        var token = await Authenticate(UserId, UserId);
        using var missing = await Post(
            "/dbtb-prd/025348/api/message/get_message_info",
            new object?[]
            {
                new Dictionary<string, object?> { ["userId"] = token },
                new object?[] { 0, 0, "missing" }
            });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    [Fact]
    public async Task MatchingServerInfoIsNotAnsweredBeforeTheClientsOldConnectionIsGone()
    {
        // Live 2026-12-07: the Raider's game reconnects twice in half a second after a match. It refuses to connect
        // while its old connection's thread runs (65-200 ms), so a faster answer ends in NETWORK CONNECTION ERROR.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await ReadMatchingHandout();
        Assert.True(clock.ElapsedMilliseconds >= 400, $"answered after {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task ConfiguredFixedKeysAreHandedOutInClientOrderAndRegistered()
    {
        // Development override: with all four Diarkis keys configured (IV=01.., AES=02.., SID=03.., HMAC=04..)
        // every handout carries that set. The client reads [host, port, SID, AES key, IV, HMAC key].
        using var factory = new FixedDiarkisKeysApiFactory();
        using var client = factory.CreateClient();
        using var content = new ByteArrayContent(
            MessagePackSerializer.Serialize(AuthenticatedBody(UserId.ToString()), MessagePackHttp.Options));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-messagepack");
        using var response = await client.PostAsync("/dbtb-prd/025348/api/battle/get_diarkis_matching_server_info", content);
        var payload = ObjectTree.List(ObjectTree.List(await ReadResponse(response))[1]);
        var server = ObjectTree.List(payload[1]);

        Assert.Equal(string.Concat(Enumerable.Repeat("03", 16)), ObjectTree.Text(server[2]));
        Assert.Equal(string.Concat(Enumerable.Repeat("02", 16)), ObjectTree.Text(server[3]));
        Assert.Equal(string.Concat(Enumerable.Repeat("01", 16)), ObjectTree.Text(server[4]));
        Assert.Equal(string.Concat(Enumerable.Repeat("04", 16)), ObjectTree.Text(server[5]));

        var registry = factory.Services.GetRequiredService<BreakerServer.Services.SessionKeyRegistry>();
        Assert.True(registry.TryGet(ObjectTree.Text(server[2]), out _));
    }

    [Theory]
    [InlineData("Breaker:MatchSize", "0")]
    [InlineData("Breaker:MatchSize", "9")]
    [InlineData("Breaker:MinHumans", "9")]
    [InlineData("Breaker:FillAfterSeconds", "-1")]
    [InlineData("Breaker:FillAfterSeconds", "Infinity")]
    [InlineData("Breaker:FillAfterSeconds", "86401")]
    public void InvalidMatchSettingsFailAtStartup(string key, string value)
    {
        using var factory = new InvalidSettingApiFactory(key, value);

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e.Message.Contains("Breaker:MatchSize must be 1-8", StringComparison.Ordinal))
                return;
        Assert.Fail($"No validation message in: {ex}");
    }

    private sealed class InvalidSettingApiFactory(string key, string value) : BreakerApiFactory
    {
        protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings() => [new(key, value)];
    }

    private sealed class FixedDiarkisKeysApiFactory : BreakerApiFactory
    {
        protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings() =>
        [
            new("Breaker:DiarkisIvKey", string.Concat(Enumerable.Repeat("01", 16))),
            new("Breaker:DiarkisAesKey", string.Concat(Enumerable.Repeat("02", 16))),
            new("Breaker:DiarkisSidKey", string.Concat(Enumerable.Repeat("03", 16))),
            new("Breaker:DiarkisHashKey", string.Concat(Enumerable.Repeat("04", 16)))
        ];
    }

    // Shop purchase (2026-11-13): the price (last number of the item entry) is taken from Zeni = status part 1 [2]
    // and the Raider is added to rival/get_list; without enough Zeni nothing changes. Uses the first Raider in
    // Assets/shop.json, whatever it is.
    [Fact]
    public async Task ShopPaymentTakesZeniAndAddsTheRaider()
    {
        const long buyer = 76561198000000006;
        var token = await Authenticate(buyer, buyer);

        using var info = await Post("/dbtb-prd/025348/api/shop/get_info_category",
            new object?[] { new Dictionary<string, object?> { ["userId"] = token }, new object?[] { "en", 1, 500, 0 } });
        var lineup = ObjectTree.List(ObjectTree.List(ObjectTree.List(await ReadResponse(info))[1])[5]);
        var product = ObjectTree.List(lineup.First(p =>
            ObjectTree.Text(ObjectTree.List(ObjectTree.List(ObjectTree.List(p)[13])[0])[1]) == "RivalID"));
        var item = ObjectTree.List(ObjectTree.List(product[13])[0]);
        var productId = ObjectTree.Int32(item[0]);
        var raider = ObjectTree.Int32(item[2]);
        var price = ObjectTree.Int64(item[3]);
        Assert.Equal(2, ObjectTree.Int32(product[4])); // Zeni

        object?[] Buy() => new object?[]
        {
            new Dictionary<string, object?> { ["userId"] = token }, new object?[] { 1, productId, 1, "" }
        };

        // A new player has 0 Zeni: refused, nothing added.
        using (var refused = await Post("/dbtb-prd/025348/api/shop/payment", Buy()))
            Assert.NotEqual(0, ObjectTree.Int32(ObjectTree.List(ObjectTree.List(await ReadResponse(refused))[1])[0]));

        using (var scope = _factory.Services.CreateScope())
        {
            var accounts = scope.ServiceProvider.GetRequiredService<BreakerServer.Services.AccountService>();
            var user = await accounts.GetAsync(buyer, CancellationToken.None);
            var status = accounts.OwnStatus(user);
            ObjectTree.List(status[1])[2] = price + 50;
            await accounts.SaveStatusAsync(user, status, CancellationToken.None);
        }

        using (var bought = await Post("/dbtb-prd/025348/api/shop/payment", Buy()))
            Assert.Equal(0, ObjectTree.Int32(ObjectTree.List(ObjectTree.List(await ReadResponse(bought))[1])[0]));

        using var rivals = await Post("/dbtb-prd/025348/api/rival/get_list", AuthenticatedBody(token));
        var owned = ObjectTree.List(ObjectTree.List(ObjectTree.List(await ReadResponse(rivals))[1])[1]);
        Assert.Contains(owned, r => ObjectTree.Int32(ObjectTree.List(r)[0]) == raider);

        using var statusReply = await Post("/dbtb-prd/025348/api/patroller/get_status", AuthenticatedBody(token));
        var part1 = ObjectTree.List(ObjectTree.List(ObjectTree.List(await ReadResponse(statusReply))[1])[1]);
        Assert.Equal(50, ObjectTree.Int64(part1[2]));
    }

    [Fact]
    public async Task AcceptedFriendRequestPutsBothPlayersOnEachOthersList()
    {
        const long alice = 76561198000000101, bob = 76561198000000102;
        var aliceToken = await Authenticate(alice, alice);
        var bobToken = await Authenticate(bob, bob);
        Assert.Equal(new object?[] { 0, "US", 0 },
            (await Call(aliceToken, "user/create_user_info", "US", "en", alice.ToString())).Select(x => x is string ? x : (object)ObjectTree.Int32(x)));
        await Call(aliceToken, "patroller/get_status", "Alice", "alice_steam");
        await Call(bobToken, "patroller/get_status", "Bob", "bob_steam");
        await Call(aliceToken, "user/update_avatar", "ABCD01");

        Assert.Equal(0, ObjectTree.Int32((await Call(aliceToken, "friend/send_friend_request", bob.ToString()))[0]));

        var requests = await Call(bobToken, "friend/get_friend_list", 2, 100, 0);
        Assert.Equal(2, ObjectTree.Int32(requests[1]));
        Assert.Equal(1, ObjectTree.Int32(requests[2]));
        var request = ObjectTree.List(ObjectTree.List(requests[3]).Single());
        Assert.Equal(9, request.Count);
        Assert.Equal(alice.ToString(), ObjectTree.Text(request[0]));
        Assert.Equal("Alice", ObjectTree.Text(request[1]));
        Assert.Equal(3, ObjectTree.Int32(request[2]));
        Assert.True(ulong.TryParse(ObjectTree.Text(request[3]), out _));
        Assert.Equal("alice_steam", ObjectTree.Text(request[4]));
        Assert.Equal("ABCD01", ObjectTree.Text(request[7]));

        var accepted = await Call(bobToken, "friend/accept_friend_request", alice.ToString(), 1, 100, 0);
        Assert.Equal(1, ObjectTree.Int32(accepted[1]));
        Assert.Equal(1, ObjectTree.Int32(accepted[2]));
        Assert.Equal(alice.ToString(), ObjectTree.Text(ObjectTree.List(ObjectTree.List(accepted[3]).Single())[0]));
        Assert.Empty(ObjectTree.List((await Call(bobToken, "friend/get_friend_list", 2, 100, 0))[3]));

        var aliceFriends = await Call(aliceToken, "friend/get_friend_list", 1, 100, 0);
        var friend = ObjectTree.List(ObjectTree.List(aliceFriends[3]).Single());
        Assert.Equal("Bob", ObjectTree.Text(friend[1]));
        Assert.Equal(0, ObjectTree.Int32(friend[8]));

        var favorite = await Call(aliceToken, "friend/update_favorite_status",
            new object?[] { new object?[] { bob.ToString(), 1 } }, 1, 100, 0);
        Assert.Equal(1, ObjectTree.Int32(ObjectTree.List(ObjectTree.List(favorite[3]).Single())[8]));

        var deleted = await Call(aliceToken, "friend/delete_friend", bob.ToString(), 1, 100, 0);
        Assert.Equal(0, ObjectTree.Int32(deleted[2]));
        Assert.Empty(ObjectTree.List((await Call(bobToken, "friend/get_friend_list", 1, 100, 0))[3]));
    }

    [Fact]
    public async Task BlockingSomeoneDropsTheFriendshipAndHidesTheirRequestUntilUnblocked()
    {
        const long carol = 76561198000000103, dave = 76561198000000104;
        var carolToken = await Authenticate(carol, carol);
        var daveToken = await Authenticate(dave, dave);
        await Call(daveToken, "friend/send_friend_request", carol.ToString());
        await Call(carolToken, "friend/accept_friend_request", dave.ToString(), 1, 100, 0);

        Assert.Equal(0, ObjectTree.Int32((await Call(carolToken, "block/add_block_user", (object)new object?[] { dave.ToString() }))[0]));
        Assert.Empty(ObjectTree.List((await Call(daveToken, "friend/get_friend_list", 1, 100, 0))[3]));

        var blocked = await Call(carolToken, "block/get_block_list", 100, 0);
        Assert.Equal(1, ObjectTree.Int32(blocked[1]));
        var entry = ObjectTree.List(ObjectTree.List(blocked[2]).Single());
        Assert.Equal(5, entry.Count);
        Assert.Equal(dave.ToString(), ObjectTree.Text(entry[0]));

        await Call(daveToken, "friend/send_friend_request", carol.ToString());
        Assert.Empty(ObjectTree.List((await Call(carolToken, "friend/get_friend_list", 2, 100, 0))[3]));

        var unblocked = await Call(carolToken, "block/delete_block_user", dave.ToString(), 100, 0);
        Assert.Equal(0, ObjectTree.Int32(unblocked[1]));
        Assert.Empty(ObjectTree.List(unblocked[2]));

        await Call(daveToken, "friend/send_friend_request", carol.ToString());
        await Call(carolToken, "block/add_block_user", (object)new object?[] { dave.ToString() });
        Assert.Empty(ObjectTree.List((await Call(carolToken, "friend/get_friend_list", 2, 100, 0))[3]));
        await Call(carolToken, "block/delete_block_user", dave.ToString(), 100, 0);
        var request = ObjectTree.List(ObjectTree.List((await Call(carolToken, "friend/get_friend_list", 2, 100, 0))[3]).Single());
        Assert.Equal(dave.ToString(), ObjectTree.Text(request[0]));
    }

    [Fact]
    public async Task FriendCodeStaysTheSameAndCanOnlyBeEnteredOnceByOthers()
    {
        const long erin = 76561198000000105, frank = 76561198000000106;
        var erinToken = await Authenticate(erin, erin);
        var frankToken = await Authenticate(frank, frank);

        var code = ObjectTree.Text((await Call(erinToken, "friend_code/create_friend_code"))[1]);
        Assert.Equal(code, ObjectTree.Text((await Call(erinToken, "friend_code/create_friend_code"))[1]));

        Assert.NotEqual(0, ObjectTree.Int32((await Call(erinToken, "friend_code/enter_friend_code", code))[0]));
        Assert.NotEqual(0, ObjectTree.Int32((await Call(frankToken, "friend_code/enter_friend_code", "NOPE1234"))[0]));

        var entered = await Call(frankToken, "friend_code/enter_friend_code", code.ToLowerInvariant());
        Assert.Equal(3, entered.Count);
        Assert.Equal(0, ObjectTree.Int32(entered[0]));
        Assert.NotEqual(0, ObjectTree.Int32((await Call(frankToken, "friend_code/enter_friend_code", code))[0]));

        Assert.Equal(1, ObjectTree.Int32((await Call(erinToken, "friend_code/create_friend_code"))[3]));
        var request = ObjectTree.List(ObjectTree.List((await Call(erinToken, "friend/get_friend_list", 2, 100, 0))[3]).Single());
        Assert.Equal(frank.ToString(), ObjectTree.Text(request[0]));
    }

    [Fact]
    public async Task FriendsWithAnOpenDiarkisSessionShowOnlineAndComeFirst()
    {
        const long gina = 76561198000000108, hank = 76561198000000109, ivy = 76561198000000110;
        var ginaToken = await Authenticate(gina, gina);
        var hankToken = await Authenticate(hank, hank);
        var ivyToken = await Authenticate(ivy, ivy);
        foreach (var (token, id) in new[] { (hankToken, hank), (ivyToken, ivy) })
        {
            await Call(token, "friend/send_friend_request", gina.ToString());
            await Call(ginaToken, "friend/accept_friend_request", id.ToString(), 1, 100, 0);
        }

        var presence = _factory.Services.GetRequiredService<BreakerServer.Services.PlayerPresence>();
        presence.Open("matching:test-ivy", ivyToken);
        var friends = ObjectTree.List((await Call(ginaToken, "friend/get_friend_list", 1, 100, 0))[3])
            .Select(x => ObjectTree.List(x)).ToList();
        Assert.Equal([ivy.ToString(), hank.ToString()], friends.Select(x => ObjectTree.Text(x[0])));
        Assert.Equal([1, 0], friends.Select(x => ObjectTree.Int32(x[5])));

        presence.Close("matching:test-ivy");
        var after = ObjectTree.List((await Call(ginaToken, "friend/get_friend_list", 1, 100, 0))[3]);
        Assert.All(after, x => Assert.Equal(0, ObjectTree.Int32(ObjectTree.List(x)[5])));
    }

    [Fact]
    public async Task UserSettingIsSavedOnTheAccount()
    {
        const long player = 76561198000000107;
        var token = await Authenticate(player, player);
        await Call(token, "game_setting/update_user_setting", 2, 1);
        await Call(token, "game_setting/update_user_setting", 2, 0);
        await Call(token, "game_setting/update_user_setting", 5, 3);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BreakerServer.Data.BreakerDbContext>();
        Assert.Equal("{\"2\":0,\"5\":3}", db.PatrollerUsers.Single(x => x.UserId == player).SettingsJson);
    }

    private async Task<List<object?>> Call(string token, string path, params object?[] args)
    {
        using var response = await Post("/dbtb-prd/025348/api/" + path,
            new object?[] { new Dictionary<string, object?> { ["userId"] = token }, args });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return ObjectTree.List(ObjectTree.List(await ReadResponse(response))[1]);
    }

    private async Task<string> Authenticate(long numericId, long ticketUserId, HttpClient? client = null)
    {
        using var response = await Post("/025348/api/user/auth", AuthBody(numericId, ticketUserId), client);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = ObjectTree.List(await ReadResponse(response));
        var result = ObjectTree.List(body[1]);
        Assert.Equal(0, ObjectTree.Int32(result[0]));
        return ObjectTree.Text(ObjectTree.List(result[1], 1)[0]);
    }

    private Task<HttpResponseMessage> Post(string path, object? body, HttpClient? client = null) =>
        PostBytes(path, MessagePackSerializer.Serialize(body, MessagePackHttp.Options), client);

    private async Task<HttpResponseMessage> PostBytes(string path, byte[] bytes, HttpClient? client = null)
    {
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-messagepack");
        return await (client ?? _client).PostAsync(path, content);
    }

    private static async Task<object?> ReadResponse(HttpResponseMessage response) =>
        ObjectTree.Normalize(MessagePackSerializer.Deserialize<object>(
            await response.Content.ReadAsByteArrayAsync(),
            MessagePackHttp.Options));

    private static object[] AuthenticatedBody(string userId) =>
        [new Dictionary<string, object?> { ["userId"] = userId }, new List<object?>()];

    private static object[] AuthBody(long numericId, long ticketUserId) =>
        [new Dictionary<string, object?>(), new object?[]
        {
            numericId,
            Convert.ToHexString(LocalTicket((ulong)ticketUserId)),
            0
        }];

    private static byte[] LocalTicket(ulong userId)
    {
        var ticket = new byte[32];
        "BRVAUTH1"u8.CopyTo(ticket);
        BinaryPrimitives.WriteUInt32LittleEndian(ticket.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(ticket.AsSpan(12, 8), userId);
        BinaryPrimitives.WriteUInt32LittleEndian(ticket.AsSpan(20, 4), 1);

        var hash = 14695981039346656037UL;
        foreach (var value in ticket.AsSpan(0, 24))
        {
            hash ^= value;
            hash *= 1099511628211UL;
        }
        BinaryPrimitives.WriteUInt64LittleEndian(ticket.AsSpan(24, 8), hash);
        return ticket;
    }
}
