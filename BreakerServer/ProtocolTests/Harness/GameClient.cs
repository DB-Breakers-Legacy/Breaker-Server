using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using BreakerServer.Protocol.Diarkis;
using BreakerServer.Protocol.Game;
using BreakerServer.Services;
using MessagePack;
using Xunit.Sdk;

namespace BreakerServer.ProtocolTests.Harness;

/// <summary>A game message the server sent (reply or push), decoded from the live CSMS frame.</summary>
internal sealed record GameReply(int Id, uint Serial, JsonObject Data, ushort Command, string UserId);

/// <summary>A non-game command the server sent (room command, init reply, redirect, ...), decrypted.</summary>
internal sealed record RoomReply(ushort Command, byte Version, byte? Status, byte[] Plaintext);

/// <summary>
/// A synthetic game client for the protocol harness (roadmap M2a). It speaks what the real client was seen to
/// send on 2026-11-10..12: SYN with the SID, the init command, then Diarkis custom commands (12000 / 22000 /
/// 32000 / 42000) whose body is a CSMS game message (54-byte header + MessagePack {title_cd, platform, user_id,
/// id, data}). Every reliable datagram from the server is acknowledged and de-duplicated, as the client does.
/// Failures name the client and the stage, so a multi-client run says who stopped where.
/// </summary>
internal sealed class GameClient : IDisposable
{
    private readonly UdpClient _udp;
    private readonly CancellationToken _ct;
    private readonly List<GameReply> _inbox = [];
    private readonly HashSet<int> _seenServerSequences = [];
    private readonly HashSet<int> _taken = [];
    private readonly List<RoomReply> _rooms = [];
    private readonly HashSet<int> _roomsTaken = [];
    private int _sequence;
    private uint _serial = 24;

    private GameClient(string name, int n, int serverPort, SessionKeys issued, CancellationToken ct)
    {
        Name = name;
        UserId = HarnessUserId(n);
        SteamId = 76561199900000000 + n;
        LocalAddress = $"100.64.42.{36 + n}:50197";
        _ct = ct;
        Keys = SecureEnvelope.FromHex(issued.Sid, issued.Aes, issued.Iv, issued.Mac);
        _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        _udp.Connect(new IPEndPoint(IPAddress.Loopback, serverPort));
    }

    public string Name { get; }
    public string UserId { get; }
    /// <summary>The test SteamID this client puts in its SDP's <c>pf_uid</c>: 76561199900000000 + n.</summary>
    public long SteamId { get; }
    public DiarkisKeySet Keys { get; }
    /// <summary>The local address this client lists in its first heartbeat: 100.64.42.(36 + n):50197.</summary>
    public string LocalAddress { get; }
    /// <summary>The 8 time bytes of the first heartbeat: the client's clock in ms since 1970, low byte first. Bytes 4-7
    /// (the clock's upper half) are <c>A2 01 00 00</c> since 21 Nov 2026 (decomp notes diarkis_room_commands.md).</summary>
    public static readonly byte[] InitTime = [1, 2, 3, 4, 0xA2, 0x01, 0x00, 0x00];
    /// <summary>The serial of the last request sent (the server echoes it in the reply header).</summary>
    public uint LastSerial => _serial;
    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    /// <summary>Every game message received so far, in arrival order (for diagnostics).</summary>
    public IReadOnlyList<GameReply> Received => _inbox;

    /// <summary>The live client's user id is the 32-character login token.</summary>
    public static string HarnessUserId(int n) => $"HARNESS{n:D25}";

    public static async Task<GameClient> ConnectAsync(
        string name, int n, int serverPort, SessionKeys issued, CancellationToken ct)
    {
        var client = new GameClient(name, n, serverPort, issued, ct);
        await client.SynAsync();
        await client.InitAsync();
        return client;
    }

    /// <summary>Sends game message <paramref name="id"/> (e.g. 12012) on its family's Diarkis command (12000).</summary>
    public Task SendAsync(int id, JsonObject data, byte version = 0) => SendJsonTextAsync(id, data.ToJsonString(), version);

    /// <summary>Like <see cref="SendAsync"/> with the body as raw JSON text (for malformed bodies such as an array).</summary>
    public Task SendJsonTextAsync(int id, string json, byte version = 0) =>
        SendRoomCommandAsync((ushort)(id - id % 1000), version, BuildRequestFrame(UserId, id, json, ++_serial));

    /// <summary>Sends a raw Diarkis command (e.g. room command 115) with this plaintext body.</summary>
    public Task SendRoomCommandAsync(ushort command, byte version, byte[] plaintext)
    {
        var envelope = CommandEnvelopeCodec.Build(
            command, DiarkisPacketFactory.Combine(Keys.Sid, SecureEnvelope.Encrypt(plaintext, Keys)), version);
        return SendRawAsync(DiarkisPacketFactory.Combine(
            DatagramHeader.Pack(_sequence++, (byte)DiarkisDatagramType.Reliable), envelope));
    }

    /// <summary>Waits for the next not-yet-consumed non-game command with this command number.</summary>
    public async Task<RoomReply> ExpectRoomCommandAsync(ushort command, string stage, TimeSpan? within = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        limit.CancelAfter(within ?? TimeSpan.FromSeconds(5));
        while (true)
        {
            for (var i = 0; i < _rooms.Count; i++)
            {
                if (_rooms[i].Command == command && _roomsTaken.Add(i))
                    return _rooms[i];
            }
            try
            {
                await ReceiveOneAsync(limit.Token);
            }
            catch (OperationCanceledException) when (!_ct.IsCancellationRequested)
            {
                throw new XunitException(
                    $"[{Name}] stage '{stage}': no command {command} within {(within ?? TimeSpan.FromSeconds(5)).TotalSeconds:0.#} s. " +
                    $"Commands so far: {string.Join(", ", _rooms.Select(r => r.Command))}");
            }
        }
    }

    /// <summary>Waits for the next not-yet-consumed game message with this id.</summary>
    public async Task<GameReply> ExpectAsync(int id, string stage, TimeSpan? within = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        limit.CancelAfter(within ?? TimeSpan.FromSeconds(5));
        while (true)
        {
            for (var i = 0; i < _inbox.Count; i++)
            {
                if (_inbox[i].Id == id && _taken.Add(i))
                    return _inbox[i];
            }
            try
            {
                await ReceiveOneAsync(limit.Token);
            }
            catch (OperationCanceledException) when (!_ct.IsCancellationRequested)
            {
                throw new XunitException(
                    $"[{Name}] stage '{stage}': no message {id} within {(within ?? TimeSpan.FromSeconds(5)).TotalSeconds:0.#} s. " +
                    $"Received so far: {Describe()}");
            }
        }
    }

    public string Describe() =>
        _inbox.Count == 0 ? "(nothing)" : string.Join(", ", _inbox.Select(r => r.Id));

    public Task FinAsync() => SendRawAsync(DiarkisPacketFactory.Combine(
        DatagramHeader.Pack(_sequence, (byte)DiarkisDatagramType.Fin), Keys.Sid));

    public void Dispose() => _udp.Dispose();

    // ------------------------------------------------------------------ transport

    private async Task SynAsync()
    {
        var syn = DiarkisPacketFactory.Combine(DatagramHeader.Pack(0, (byte)DiarkisDatagramType.Syn), Keys.Sid);
        while (true)
        {
            await SendRawAsync(syn);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            attempt.CancelAfter(TimeSpan.FromMilliseconds(100));
            try
            {
                while (true)
                {
                    var packet = (await _udp.ReceiveAsync(attempt.Token)).Buffer;
                    if (packet.Length >= 4 && packet[3] == (byte)DiarkisDatagramType.Ack)
                        return;
                }
            }
            catch (OperationCanceledException) when (!_ct.IsCancellationRequested)
            {
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused)
            {
            }
        }
    }

    // The live first heartbeat (command 1, sub_140DD2820): 8 time bytes, then a text list of the client's own local
    // addresses (4-byte BE length + ASCII each).
    private Task InitAsync()
    {
        var address = Encoding.ASCII.GetBytes(LocalAddress);
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)address.Length);
        var plaintext = DiarkisPacketFactory.Combine(InitTime, length, address);
        var envelope = CommandEnvelopeCodec.Build(
            0x0001, DiarkisPacketFactory.Combine(Keys.Sid, SecureEnvelope.Encrypt(plaintext, Keys)), 0);
        return SendRawAsync(DiarkisPacketFactory.Combine(
            DatagramHeader.Pack(_sequence++, (byte)DiarkisDatagramType.Reliable), envelope));
    }

    /// <summary>Reads one datagram: ACKs reliable ones, drops duplicates, keeps game messages.</summary>
    private async Task ReceiveOneAsync(CancellationToken ct)
    {
        var packet = (await _udp.ReceiveAsync(ct)).Buffer;
        if (packet.Length < 15 ||
            packet[3] is not ((byte)DiarkisDatagramType.Reliable or (byte)DiarkisDatagramType.Retransmit) ||
            !packet.AsSpan(4, 4).SequenceEqual(CommandEnvelopeCodec.Magic))
            return;   // ACKs, unreliable pushes and anything else

        var header = DatagramHeader.Parse(packet);
        await SendRawAsync(DiarkisPacketFactory.Combine(
            DatagramHeader.Pack(header.Sequence, (byte)DiarkisDatagramType.Ack), Keys.Sid));
        if (!_seenServerSequences.Add(header.Sequence))
            return;

        var envelope = CommandEnvelopeCodec.Parse(header.Payload, fromClient: false);
        var decrypted = SecureEnvelope.Decrypt(envelope.Body, Keys);
        if (!decrypted.HmacOk || decrypted.Plaintext is null)
            throw new XunitException($"[{Name}] server datagram {header.Sequence} failed to decrypt: {decrypted.Note}");
        var plaintext = decrypted.Plaintext;
        if (plaintext.Length < 4 || !plaintext.AsSpan(0, 4).SequenceEqual("CSMS"u8))
        {
            // Room and transport commands (init reply, hole punch, redirect, 115, ...) go to the second inbox.
            _rooms.Add(new RoomReply(envelope.Command, envelope.Version, envelope.Status, plaintext));
            return;
        }

        var message = GameMessage.Parse(plaintext);
        var data = string.IsNullOrEmpty(message.Data) ? [] : JsonNode.Parse(message.Data) as JsonObject ?? [];
        _inbox.Add(new GameReply(message.Id, message.Serial, data, envelope.Command, message.UserId));
    }

    private Task SendRawAsync(byte[] packet) => _udp.SendAsync(packet, _ct).AsTask();

    /// <summary>The client's request frame: header (magic, app version, flags, user id, serial, message id)
    /// then the MessagePack map the client writes (title_cd, platform, user_id, id, data).</summary>
    public static byte[] BuildRequestFrame(string userId, int id, string json, uint serial)
    {
        var header = new byte[GameMessage.HeaderLength];
        "CSMS"u8.CopyTo(header);
        "09.01"u8.CopyTo(header.AsSpan(4));
        Encoding.ASCII.GetBytes(userId).AsSpan(0, Math.Min(32, userId.Length)).CopyTo(header.AsSpan(14, 32));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(46, 4), serial);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(50, 4), (uint)id);
        var body = MessagePackSerializer.Serialize(new Dictionary<string, object>
        {
            ["title_cd"] = "025348",
            ["platform"] = 3,
            ["user_id"] = userId,
            ["id"] = id,
            ["data"] = json,
        });
        return [.. header, .. body];
    }
}
