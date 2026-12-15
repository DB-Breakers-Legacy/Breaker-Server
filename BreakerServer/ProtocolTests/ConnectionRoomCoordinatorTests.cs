using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using BreakerServer.Configuration;
using BreakerServer.Protocol.Diarkis;
using BreakerServer.Services;
using Microsoft.Extensions.Options;
using Xunit;

namespace BreakerServer.ProtocolTests;

public sealed class ConnectionRoomCoordinatorTests
{
    [Fact]
    public void EightMembersAttachExchangeMeshRelayAndDissolve()
    {
        var matchmaking = CreateMatchmaking();
        var connectionId = Assemble(matchmaking);
        var rooms = new ConnectionRoomCoordinator(matchmaking);
        var users = Enumerable.Range(1, 8).Select(UserId).ToArray();
        var connDiarkisRoomId = matchmaking.FindConnectionGroup(UserId(1))!.BattleRoomId + "-conn";

        foreach (var userId in users)
        {
            var attached = rooms.Handle(new CsmsPacket(userId, 3, 22001, "025348",
                JsonSerializer.Serialize(new { connectionRoomId = connectionId }), false));
            Assert.Equal(23001U, attached[0].SubId);
            Assert.Equal(connDiarkisRoomId, JsonDocument.Parse(attached[0].Data)
                .RootElement.GetProperty("diarkisRoomId").GetString());
            if (userId != users[^1])
            {
                Assert.Single(attached);   // 22100 waits for the last human
            }
            else
            {
                // The last attach: 22100 to all eight members, each listing all eight users. Everyone attached
                // with 22001, so the room has no host and nobody waits for a host SDP (the pre-E0 behaviour).
                var joined = attached.Skip(1).ToArray();
                Assert.All(joined, x => Assert.Equal(22100U, x.SubId));
                Assert.Equal(users.Order(StringComparer.Ordinal), joined.Select(x => x.TargetUserId).Order(StringComparer.Ordinal));
                Assert.All(joined, x => Assert.Equal(users.Order(StringComparer.Ordinal), JsonDocument.Parse(x.Data).RootElement
                    .GetProperty("roomMemberList").EnumerateArray().Select(m => m.GetProperty("userId").GetString()!)
                    .Order(StringComparer.Ordinal)));
            }
            rooms.SetEndpoints(userId, $"192.0.2.{Array.IndexOf(users, userId) + 1}:5000", [$"192.168.1.{Array.IndexOf(users, userId) + 1}:5000"]);
        }

        // The synthetic mesh (out of scope) keeps its own 52-character room id, read from the cmd 101 reply.
        var first = users[0];
        var create = rooms.HandleRoomCommand(first, Envelope(101, []));
        Assert.Equal(56, create.Single().Plaintext.Length);
        var diarkisRoomId = Encoding.ASCII.GetString(create[0].Plaintext, 4, 52);

        for (var index = 0; index < users.Length; index++)
        {
            // 103 is RoomBroadcast (it replaced the Nov-08 "member-ID registration" here): the 7 others get the message.
            var broadcastMessage = Enumerable.Repeat((byte)index, 16).ToArray();
            var broadcast = DiarkisPacketFactory.Combine([1], Encoding.ASCII.GetBytes(diarkisRoomId), broadcastMessage);
            var messages = rooms.HandleRoomCommand(users[index], Envelope(103, broadcast));
            Assert.Equal(users.Where(x => x != users[index]), messages.Select(x => x.TargetUserId));
            Assert.All(messages, x => Assert.Equal(DiarkisPacketFactory.Combine(U32(16), broadcastMessage), x.Plaintext));
        }

        // 127 from one member: the P2P sync push to all eight, with all eight address lists.
        var sync = rooms.HandleRoomCommand(first, Envelope(127, [0], version: 1));
        Assert.Equal(users, sync.Select(x => x.TargetUserId).ToArray());
        Assert.Equal(users, ReadP2PSync(sync[0].Plaintext).Peers.Select(x => x.Id).ToArray());

        var poll = rooms.HandleRoomCommand(first, Envelope(11, []));
        Assert.Equal(9 * 22, poll[0].Plaintext.Length);
        for (var peer = 1; peer <= 7; peer++)
            rooms.HandleRoomCommand(first, Envelope(301, []));
        Assert.Equal(7, rooms.P2PCompleted(first));

        var profile = DiarkisPacketFactory.Combine([0, 0x12], Uid(first), [1, 0, 2, 0, 0, 0]);
        var profileRelay = rooms.HandleRoomCommand(first, Envelope(19, profile));
        Assert.Equal(7, profileRelay.Count);
        Assert.All(profileRelay, x => Assert.False(x.Reliable));
        Assert.All(profileRelay, x => Assert.Equal(25, x.Plaintext.Length));

        var addressed = new byte[104];
        addressed[0] = 0;
        Encoding.ASCII.GetBytes(diarkisRoomId).CopyTo(addressed, 1);
        BinaryPrimitives.WriteUInt32BigEndian(addressed.AsSpan(53, 4), 22);
        BinaryPrimitives.WriteUInt32BigEndian(addressed.AsSpan(57, 4), 18);
        Uid(users[1]).CopyTo(addressed, 61);
        addressed[79] = 0x12;
        Uid(first).CopyTo(addressed, 80);
        addressed[100] = 1;
        var addressedRelay = rooms.HandleRoomCommand(first, Envelope(24, addressed));
        Assert.Single(addressedRelay);
        Assert.Equal(users[1], addressedRelay[0].TargetUserId);
        Assert.Equal(25, addressedRelay[0].Plaintext.Length);

        var message = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray();
        var relayPayload = BuildMessage(diarkisRoomId, [users[1], users[2]], message, reliable: false);
        var relayed = rooms.HandleRoomCommand(first, Envelope(104, relayPayload));
        Assert.Equal(2, relayed.Count);
        Assert.All(relayed, x => Assert.False(x.Reliable));
        Assert.All(relayed, x => Assert.Equal(message, x.Plaintext.AsSpan(4).ToArray()));
        Assert.Throws<InvalidDataException>(() =>
            rooms.HandleRoomCommand(UserId(9), Envelope(104, relayPayload)));

        // RoomRegister: the bots-mode answer (version 1, status 1, empty payload; C1 ruling).
        var registered = Assert.Single(rooms.HandleRoomCommand(first, Envelope(115, [])));
        Assert.Equal(1, registered.Version);
        Assert.Equal(1, registered.Status);
        Assert.Empty(registered.Plaintext);
        // 22002 is the end-of-match report (C3): each member gets 23002 {status:0} and stays; no 22105.
        for (var index = 7; index >= 0; index--)
        {
            var reported = Assert.Single(rooms.Handle(new CsmsPacket(users[index], 3, 22002, "025348",
                JsonSerializer.Serialize(new { roomId = connDiarkisRoomId, usertList = Array.Empty<object>() }), false)));
            Assert.Equal(23002U, reported.SubId);
            Assert.Equal(users[index], reported.TargetUserId);
            Assert.Equal(0, JsonDocument.Parse(reported.Data).RootElement.GetProperty("status").GetInt32());
            Assert.Equal(8, rooms.MemberCount);
        }

        // RoomLeave (cmd 102, C4): each member gets the bots-mode answer (version 1, status 1, empty) and leaves;
        // nothing goes to the others. The last one dissolves the room. The live client sends version 1; a version 0
        // (the old Detach path, which threw on 32-character tokens) is handled the same.
        for (var index = 0; index < users.Length; index++)
        {
            var userId = users[index];
            var left = Assert.Single(rooms.HandleRoomCommand(userId, Envelope(102, Uid(userId), version: (byte)(index % 2 == 0 ? 1 : 0))));
            Assert.Equal(userId, left.TargetUserId);
            Assert.Equal(102, left.Command);
            Assert.Equal(1, left.Version);
            Assert.Equal(1, left.Status);
            Assert.Empty(left.Plaintext);
        }
        Assert.Equal(0, rooms.RoomCount);
        Assert.Equal(0, rooms.MemberCount);
        Assert.Throws<InvalidDataException>(() => rooms.HandleRoomCommand(first, Envelope(11, [])));
    }

    /// <summary>A requeued user is in exactly one connection room (Review Focus 7): attaching to the new match's
    /// room leaves the old one, and room commands go to the current room.</summary>
    [Fact]
    public void AttachToANewRoom_LeavesTheOldRoom()
    {
        var matchmaking = CreateMatchmaking(matchSize: 1);
        var rooms = new ConnectionRoomCoordinator(matchmaking);
        var user = UserId(1);

        Queue(matchmaking, user);
        var oldGroup = matchmaking.FindConnectionGroup(user)!;
        Assert.Equal(23000U, rooms.Handle(Attach(user, oldGroup.BattleRoomId))[0].SubId);
        Assert.Equal(1, rooms.RoomCount);

        // The user queues again (12000/12017): a new match group replaces the old one.
        Queue(matchmaking, user);
        var newGroup = matchmaking.FindConnectionGroup(user)!;
        Assert.NotEqual(oldGroup.ConnectionRoomId, newGroup.ConnectionRoomId);
        var attached = rooms.Handle(Attach(user, newGroup.BattleRoomId));
        Assert.Equal(newGroup.BattleRoomId + "-conn", JsonDocument.Parse(attached[0].Data)
            .RootElement.GetProperty("diarkisRoomId").GetString());

        Assert.Equal(1, rooms.RoomCount);
        Assert.Equal(1, rooms.MemberCount);
        var registered = Assert.Single(rooms.HandleRoomCommand(user, Envelope(115, [])));
        Assert.Equal(115, registered.Command);
        Assert.Equal(1, registered.Status);
    }

    /// <summary>E0: with a 22000 host, the last attach gives 22100 to the host only. A non-host's 22004 is forwarded
    /// and releases nothing; the host's first 22004 after all-joined gives each non-host its 22104 and then its 22100;
    /// a later host 22004 forwards 22104 only. A non-host that re-attaches after the release gets the stored host SDP
    /// and 22100 again; the host gets 22100 again.</summary>
    [Fact]
    public void HostSdpAfterAllJoined_ReleasesAllJoinedToNonHosts()
    {
        var (rooms, group, host, x, y) = ThreeMemberRoom();

        Assert.Equal([(host, 23000U)], Pairs(rooms.Handle(Attach(host, group.BattleRoomId))));
        Assert.Equal([(x, 23001U)], Pairs(rooms.Handle(Join(x, group.ConnectionRoomId))));
        Assert.Equal([(y, 23001U), (host, 22100U)], Pairs(rooms.Handle(Join(y, group.ConnectionRoomId))));

        Assert.Equal([(x, 23004U), (host, 22104U), (y, 22104U)], Pairs(rooms.Handle(Sdp(x, "{\"x\":1}"))));
        var released = rooms.Handle(Sdp(host, "{\"h\":1}"));
        Assert.Equal([(host, 23004U), (x, 22104U), (x, 22100U), (y, 22104U), (y, 22100U)], Pairs(released));
        Assert.All(released.Where(m => m.SubId == 22104), m => Assert.Equal(host, Json(m, "userId")));
        Assert.Equal([(host, 23004U), (x, 22104U), (y, 22104U)], Pairs(rooms.Handle(Sdp(host, "{\"h\":2}"))));

        rooms.RemoveMember(x);
        var again = rooms.Handle(Join(x, group.ConnectionRoomId));
        Assert.Equal([(x, 23001U), (x, 22104U), (x, 22100U)], Pairs(again));
        Assert.Equal(host, Json(again[1], "userId"));
        Assert.Equal("{\"h\":2}", Json(again[1], "sdpData"));
        Assert.Equal([(y, 23001U), (y, 22104U), (y, 22100U)], Pairs(rooms.Handle(Join(y, group.ConnectionRoomId))));
        Assert.Equal([(host, 23000U), (host, 22100U)], Pairs(rooms.Handle(Attach(host, group.BattleRoomId))));
    }

    /// <summary>E0: the host's 22004 came before the others attached. Each later non-host gets the stored host SDP
    /// with its attach reply; 22100 goes to everyone with the last attach, the last joiner's after its 22104.</summary>
    [Fact]
    public void HostSdpBeforeLastAttach_LateJoinersGetTheStoredSdpThenAllJoined()
    {
        var (rooms, group, host, x, y) = ThreeMemberRoom();

        Assert.Equal([(host, 23000U)], Pairs(rooms.Handle(Attach(host, group.BattleRoomId))));
        Assert.Equal([(host, 23004U)], Pairs(rooms.Handle(Sdp(host, "{\"h\":1}"))));
        var early = rooms.Handle(Join(x, group.ConnectionRoomId));
        Assert.Equal([(x, 23001U), (x, 22104U)], Pairs(early));
        Assert.Equal("{\"h\":1}", Json(early[1], "sdpData"));
        var last = rooms.Handle(Join(y, group.ConnectionRoomId));
        Assert.Equal([(y, 23001U), (y, 22104U), (host, 22100U), (x, 22100U), (y, 22100U)], Pairs(last));
        Assert.Equal(host, Json(last[1], "userId"));
        // Already released: a later host SDP is forwarded only.
        Assert.Equal([(host, 23004U), (x, 22104U), (y, 22104U)], Pairs(rooms.Handle(Sdp(host, "{\"h\":2}"))));
    }

    /// <summary>Live session-room cmd 104 from the non-host (run 20261130-104027, vm1 server.log lines 845-853): byte 0
    /// reliable, the room id "&lt;battleRoomId&gt;-conn" with no length prefix, a 4-byte BE recipient-block length, the
    /// recipients (4-byte BE length + token), then the message. It goes as 104 to the named recipient only.</summary>
    [Fact]
    public void RoomMessage_LiveLayout_RelaysToTheNamedRecipient()
    {
        const string live =
            "01316463333261373538393733346239352D636F6E6E00000024000000204544424246433141423834434336374239393845424134" +
            "314132383230383638000000000000000047461800000000000000000000000000030000000000000004FF9D7301001001000000" +
            "0000000000";
        const string host = "EDBBFC1AB84CC67B998EBA41A2820868";
        const string sender = "0F1E2D3C4B5A69788796A5B4C3D2E1F0";
        var matchmaking = new MatchmakingCoordinator(
            Options.Create(new BreakerOptions { UdpHost = "127.0.0.1", UdpSessionPort = 7102, MatchSize = 2 }),
            newBattleRoomId: () => "1dc32a7589734b95");
        Queue(matchmaking, host);
        Queue(matchmaking, sender);
        var group = matchmaking.FindConnectionGroup(host)!;
        var rooms = new ConnectionRoomCoordinator(matchmaking);
        rooms.Handle(Attach(host, group.BattleRoomId));
        rooms.Handle(Join(sender, group.ConnectionRoomId));

        var body = Convert.FromHexString(live);
        Assert.Equal(110, body.Length);
        var relayed = Assert.Single(rooms.HandleRoomCommand(sender, Envelope(104, body, version: 1)));

        Assert.Equal(host, relayed.TargetUserId);
        Assert.Equal(104, relayed.Command);
        // Version 1: the client's room push dispatcher (FUN_140d8d800) switches on the command only when the push's
        // version is 1; 0x68 -> FUN_140d8a630 is its only caller. A version-0 104 was ACKed and dropped (rea, 2026-11-30).
        Assert.Equal(1, relayed.Version);
        Assert.Equal(0xFF, relayed.Status);
        Assert.True(relayed.Reliable);
        // The message is everything after the recipient block: 110 - 1 - 21 (room id) - 4 - 36 (block) = 48 bytes.
        var message = body.AsSpan(62).ToArray();
        Assert.Equal(48, message.Length);
        Assert.Equal(DiarkisPacketFactory.Combine(U32(message.Length), message), relayed.Plaintext);
    }

    /// <summary>A room message that names neither the room's live id nor its legacy mesh id is rejected.</summary>
    [Fact]
    public void RoomMessage_UnknownRoomId_IsRejected()
    {
        var (rooms, group, host, x, _) = ThreeMemberRoom();
        rooms.Handle(Attach(host, group.BattleRoomId));
        rooms.Handle(Join(x, group.ConnectionRoomId));

        var body = BuildMessage("0000000000000000-conn", [host], new byte[32], reliable: true);
        var error = Assert.Throws<InvalidDataException>(() => rooms.HandleRoomCommand(x, Envelope(104, body)));
        Assert.Contains("unknown room id", error.Message);
    }

    /// <summary>127 RoomStartP2PSync (decomp diarkis_room_commands.md, "The 0x7F push"): no response (any response
    /// means "P2P failed, no peers" to the client); every member, the sender included, gets the 127 push (version 1,
    /// status 0xFF, reliable). Payload = a bytes list with one item: 16-byte AES key, 16-byte IV, 16-byte HMAC key
    /// (random, one set per room), then a text list of pairs: the member's 32-character user id, then Base64 of a text
    /// list whose first entry is its server-seen address, followed by its local addresses.</summary>
    [Fact]
    public void StartP2PSync_PushesTheRoomKeysAndEveryMembersAddressesToEveryMember()
    {
        var (rooms, a, b) = TwoMemberRoom();
        rooms.SetEndpoints(a, "100.64.0.1:50001", ["192.168.1.10:50001"]);
        rooms.SetEndpoints(b, "100.64.0.2:50002", ["192.168.1.20:50002", "10.0.0.20:50002"]);

        var pushes = rooms.HandleRoomCommand(a, Envelope(127, [0], version: 1));

        Assert.Equal([a, b], pushes.Select(x => x.TargetUserId).ToArray());   // every member, sender included
        Assert.All(pushes, x =>
        {
            Assert.Equal(127, x.Command);
            Assert.Equal(1, x.Version);
            Assert.Equal(0xFF, x.Status);
            Assert.True(x.Reliable);
        });
        var parsed = pushes.Select(x => ReadP2PSync(x.Plaintext)).ToArray();
        var keys = parsed[0].Keys;
        Assert.Equal(48, keys.Length);
        Assert.Contains(keys, x => x != 0);   // random, not the old 48 zero bytes
        Assert.All(parsed, x => Assert.Equal(keys, x.Keys));
        foreach (var (_, peers) in parsed)
        {
            Assert.Equal(2, peers.Length);
            Assert.All(peers, x => Assert.Equal(32, x.Id.Length));
            Assert.Equal(a, peers[0].Id);
            // Only the server-seen address: live (run 20261130-140543) the host also tried the peer's LAN address
            // 192.168.42.3 from the list, the DLL blocked that send (outside allowed_networks), and the session failed.
            Assert.Equal(["100.64.0.1:50001"], peers[0].Addresses);
            Assert.Equal(b, peers[1].Id);
            Assert.Equal(["100.64.0.2:50002"], peers[1].Addresses);
        }

        // A second 127 (from the other member) reuses the room's keys.
        var again = rooms.HandleRoomCommand(b, Envelope(127, [0], version: 1));
        Assert.Equal(2, again.Count);
        Assert.All(again, x => Assert.Equal(keys, ReadP2PSync(x.Plaintext).Keys));
    }

    /// <summary>A member with no known server-seen address (no heartbeat yet) is left out of the 127 list; it still
    /// gets the push.</summary>
    [Fact]
    public void StartP2PSync_LeavesOutMembersWithoutAServerSeenAddress()
    {
        var (rooms, a, b) = TwoMemberRoom();
        rooms.SetEndpoints(a, "100.64.0.1:50001", []);

        var pushes = rooms.HandleRoomCommand(b, Envelope(127, [0], version: 1));

        Assert.Equal(2, pushes.Count);
        Assert.All(pushes, x =>
        {
            var peer = Assert.Single(ReadP2PSync(x.Plaintext).Peers);
            Assert.Equal(a, peer.Id);
            Assert.Equal(["100.64.0.1:50001"], peer.Addresses);
        });
    }

    [Fact]
    public void StartP2PSync_IsSentAgainWhenALeftOutMemberGetsItsAddress()
    {
        var (rooms, a, b) = TwoMemberRoom();
        Assert.Empty(rooms.SetEndpoints(a, "100.64.0.1:50001", []));
        rooms.HandleRoomCommand(b, Envelope(127, [0], version: 1));

        var resent = rooms.SetEndpoints(b, "100.64.0.2:50002", []);

        Assert.Equal([a, b], resent.Select(x => x.TargetUserId).ToArray());
        Assert.All(resent, x => Assert.Equal([a, b], ReadP2PSync(x.Plaintext).Peers.Select(p => p.Id).ToArray()));
        Assert.Empty(rooms.SetEndpoints(b, "100.64.0.2:50002", []));
    }

    [Fact]
    public void LateJoinerGetsTheSdpOfEveryOtherMemberNotJustTheHost()
    {
        var (rooms, group, host, x, y) = ThreeMemberRoom();
        rooms.Handle(Attach(host, group.BattleRoomId));
        rooms.Handle(Sdp(host, "{\"h\":1}"));
        rooms.Handle(Join(x, group.ConnectionRoomId));
        rooms.Handle(Sdp(x, "{\"x\":1}"));

        var last = rooms.Handle(Join(y, group.ConnectionRoomId));

        Assert.Equal([(y, 23001U), (y, 22104U), (y, 22104U), (host, 22100U), (x, 22100U), (y, 22100U)], Pairs(last));
        Assert.Equal([host, x], last.Where(m => m.SubId == 22104).Select(m => Json(m, "userId")!).ToArray());
        Assert.Equal("{\"x\":1}", Json(last[2], "sdpData"));
    }

    /// <summary>103 is RoomBroadcast (client name table FUN_140da1470; decomp diarkis_room_commands.md row 0x67):
    /// body = [reliable][room id ASCII, no length prefix][message]. No response; every OTHER member gets the 103 push
    /// (version 1, status 0xFF, the sender's reliable flag) with a bytes list of one item = the message.</summary>
    [Fact]
    public void RoomBroadcast_LiveRoomId_PushesTheMessageToTheOtherMembers()
    {
        var (rooms, a, b) = TwoMemberRoom();
        var message = Enumerable.Range(1, 21).Select(x => (byte)x).ToArray();
        var body = DiarkisPacketFactory.Combine([1], Uid("1dc32a7589734b95-conn"), message);

        var push = Assert.Single(rooms.HandleRoomCommand(b, Envelope(103, body, version: 1)));

        Assert.Equal(a, push.TargetUserId);
        Assert.Equal(103, push.Command);
        Assert.Equal(1, push.Version);
        Assert.Equal(0xFF, push.Status);
        Assert.True(push.Reliable);
        Assert.Equal(DiarkisPacketFactory.Combine(U32(21), message), push.Plaintext);

        // The sender's reliable flag is kept.
        body[0] = 0;
        Assert.False(Assert.Single(rooms.HandleRoomCommand(b, Envelope(103, body, version: 1))).Reliable);
    }

    /// <summary>A broadcast naming neither the room's live id nor its legacy mesh id is rejected.</summary>
    [Fact]
    public void RoomBroadcast_UnknownRoomId_IsRejected()
    {
        var (rooms, _, b) = TwoMemberRoom();
        var body = DiarkisPacketFactory.Combine([1], Uid("0000000000000000-conn"), new byte[21]);
        var error = Assert.Throws<InvalidDataException>(() => rooms.HandleRoomCommand(b, Envelope(103, body, version: 1)));
        Assert.Contains("unknown room id", error.Message);
    }

    [Fact]
    public void PracticeRoomMembersShareA42000ConnectionRoom()
    {
        var matchmaking = CreateMatchmaking();
        var created = matchmaking.Handle(new CsmsPacket(UserId(1), 3, 32000, "025348", "{\"gameRule\":0}", false));
        var roomId = JsonDocument.Parse(created[0].Data).RootElement.GetProperty("roomId").GetString()!;
        matchmaking.Handle(new CsmsPacket(UserId(2), 3, 32001, "025348", JsonSerializer.Serialize(new { roomId }), false));
        matchmaking.Handle(new CsmsPacket(UserId(1), 3, 32017, "025348", JsonSerializer.Serialize(new { roomId }), false));
        var group = matchmaking.FindConnectionGroup(UserId(1))!;
        var rooms = new ConnectionRoomCoordinator(matchmaking);

        var host = rooms.Handle(new CsmsPacket(UserId(1), 3, 42000, "025348", JsonSerializer.Serialize(new { connectionRoomId = roomId }), false));
        Assert.Equal([(UserId(1), 43000U)], Pairs(host));
        Assert.Equal($"{group.BattleRoomId}-conn", Json(host[0], "diarkisRoomId"));

        var guest = rooms.Handle(new CsmsPacket(UserId(2), 3, 42001, "025348",
            JsonSerializer.Serialize(new { connectionRoomId = group.ConnectionRoomId }), false));
        Assert.Equal([(UserId(2), 43001U), (UserId(1), 42100U)], Pairs(guest));

        var sdp = rooms.Handle(new CsmsPacket(UserId(1), 3, 42004, "025348",
            JsonSerializer.Serialize(new { connectionRoomId = group.ConnectionRoomId, sdpData = "{\"p2p_uid\":\"1\"}" }), false));
        Assert.Equal([(UserId(1), 43004U), (UserId(2), 42104U), (UserId(2), 42100U)], Pairs(sdp));

        Assert.Equal([(UserId(2), 43003U)], Pairs(rooms.Handle(new CsmsPacket(UserId(2), 3, 42003, "025348", "{}", false))));
    }

    // Two humans with 32-character tokens: A attaches with 22000 (host), B with 22001.
    private static (ConnectionRoomCoordinator Rooms, string A, string B) TwoMemberRoom()
    {
        const string a = "EDBBFC1AB84CC67B998EBA41A2820868";
        const string b = "0F1E2D3C4B5A69788796A5B4C3D2E1F0";
        var matchmaking = new MatchmakingCoordinator(
            Options.Create(new BreakerOptions { UdpHost = "127.0.0.1", UdpSessionPort = 7102, MatchSize = 2 }),
            newBattleRoomId: () => "1dc32a7589734b95");
        Queue(matchmaking, a);
        Queue(matchmaking, b);
        var group = matchmaking.FindConnectionGroup(a)!;
        var rooms = new ConnectionRoomCoordinator(matchmaking);
        rooms.Handle(Attach(a, group.BattleRoomId));
        rooms.Handle(Join(b, group.ConnectionRoomId));
        return (rooms, a, b);
    }

    /// <summary>Reads a 127 push payload: a bytes list with one item = 48 key bytes, then (id, Base64 text list)
    /// pairs.</summary>
    internal static (byte[] Keys, (string Id, string[] Addresses)[] Peers) ReadP2PSync(byte[] payload)
    {
        var items = ReadList(payload);
        var item = Assert.Single(items);
        Assert.True(item.Length >= 48);
        var texts = ReadList(item.AsSpan(48).ToArray()).Select(Encoding.ASCII.GetString).ToArray();
        Assert.Equal(0, texts.Length % 2);
        var peers = Enumerable.Range(0, texts.Length / 2)
            .Select(i => (texts[2 * i], ReadList(Convert.FromBase64String(texts[2 * i + 1])).Select(Encoding.ASCII.GetString).ToArray()))
            .ToArray();
        return (item[..48], peers);
    }

    /// <summary>A Diarkis bytes / text list: items one after another, each a 4-byte BE length + the bytes.</summary>
    internal static List<byte[]> ReadList(byte[] data)
    {
        var items = new List<byte[]>();
        var offset = 0;
        while (offset < data.Length)
        {
            Assert.True(offset + 4 <= data.Length, "list item length runs past the end");
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
            offset += 4;
            Assert.True(offset + length <= data.Length, "list item runs past the end");
            items.Add(data.AsSpan(offset, length).ToArray());
            offset += length;
        }
        return items;
    }

    private static (ConnectionRoomCoordinator Rooms, ConnectionGroup Group, string Host, string X, string Y) ThreeMemberRoom()
    {
        var matchmaking = CreateMatchmaking(matchSize: 3);
        foreach (var index in new[] { 1, 2, 3 })
            Queue(matchmaking, UserId(index));
        return (new ConnectionRoomCoordinator(matchmaking), matchmaking.FindConnectionGroup(UserId(1))!,
            UserId(1), UserId(2), UserId(3));
    }

    private static (string, uint)[] Pairs(IEnumerable<OutgoingCsms> messages) =>
        messages.Select(m => (m.TargetUserId, m.SubId)).ToArray();

    private static string? Json(OutgoingCsms message, string name) =>
        JsonDocument.Parse(message.Data).RootElement.GetProperty(name).GetString();

    private static CsmsPacket Join(string userId, string connectionRoomId) =>
        new(userId, 3, 22001, "025348", JsonSerializer.Serialize(new { connectionRoomId }), false);

    private static CsmsPacket Sdp(string userId, string sdpData) =>
        new(userId, 3, 22004, "025348", JsonSerializer.Serialize(new { connectionRoomId = "x", sdpData }), false);

    private static CsmsPacket Attach(string userId, string battleRoomId) =>
        new(userId, 3, 22000, "025348", JsonSerializer.Serialize(new { connectionRoomId = battleRoomId }), false);

    private static MatchmakingCoordinator CreateMatchmaking(int matchSize = 8) => new(
        Options.Create(new BreakerOptions { UdpHost = "127.0.0.1", UdpSessionPort = 7102, MatchSize = matchSize }));

    private static string Assemble(MatchmakingCoordinator coordinator)
    {
        for (var index = 1; index <= 8; index++)
            Queue(coordinator, UserId(index));
        return coordinator.GetConnectionBinding(UserId(1)).ConnectionRoomId;
    }

    // Create a party room (12000) and begin matchmaking (12017).
    private static void Queue(MatchmakingCoordinator coordinator, string userId)
    {
        var created = coordinator.Handle(new CsmsPacket(userId, 3, 12000, "025348", "{\"gameRule\":0}", false));
        var roomId = JsonDocument.Parse(created[0].Data).RootElement.GetProperty("roomId").GetString()!;
        coordinator.Handle(new CsmsPacket(userId, 3, 12017, "025348",
            JsonSerializer.Serialize(new { roomId }), false));
    }

    private static CommandEnvelope Envelope(ushort command, byte[] body, byte version = 0) =>
        new(version, command, null, body.Length, body, 10 + body.Length);

    private static byte[] BuildMessage(string roomId, string[] recipients, byte[] message, bool reliable)
    {
        var recipientBlock = recipients.SelectMany(x => DiarkisPacketFactory.Combine(U32(18), Uid(x))).ToArray();
        return DiarkisPacketFactory.Combine(
            [reliable ? (byte)1 : (byte)0],
            Uid(roomId), U32(recipientBlock.Length), recipientBlock, message);
    }

    private static byte[] Uid(string value) => Encoding.ASCII.GetBytes(value);
    private static string UserId(int index) => $"10000000000000000{index}";

    private static byte[] U32(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)value);
        return bytes;
    }
}
