using System.Collections.Concurrent;
using BreakerServer.Protocol.Diarkis;
using System.Security.Cryptography;

namespace BreakerServer.Services;

public sealed record SessionKeys(string Sid, string Aes, string Iv, string Mac);

public sealed class SessionKeyRegistry(TimeProvider? clock = null)
{
    private const int MaxSessions = 4096;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    // UserId: the login token of the HTTP request that got these keys (null = not bound: fixed development keys, or a
    // request without a resolvable identity). The UDP services reject a game message claiming another user (review I3).
    private sealed record Entry(SessionKeys Keys, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string? UserId = null);

    private readonly ConcurrentDictionary<string, Entry> _keys = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public SessionKeys Create(string? userId = null)
    {
        var now = _clock.GetUtcNow();
        while (_keys.Count >= MaxSessions)
        {
            var oldest = _keys.OrderBy(x => x.Value.CreatedAt).Select(x => x.Key).FirstOrDefault();
            if (oldest is null || _keys.TryRemove(oldest, out _)) break;
        }

        static string Hex() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var keys = new SessionKeys(Hex(), Hex(), Hex(), Hex());
        _keys[keys.Sid] = new Entry(keys, now, now.Add(Lifetime), string.IsNullOrEmpty(userId) ? null : userId);
        return keys;
    }

    /// <summary>
    /// Registers a fixed key set (development override from configuration) so the UDP services can
    /// resolve it by SID like an issued one. Re-registering refreshes its lifetime.
    /// </summary>
    public SessionKeys Register(SessionKeys keys)
    {
        var normalized = new SessionKeys(
            keys.Sid.ToLowerInvariant(), keys.Aes.ToLowerInvariant(), keys.Iv.ToLowerInvariant(), keys.Mac.ToLowerInvariant());
        SecureEnvelope.FromHex(normalized.Sid, normalized.Aes, normalized.Iv, normalized.Mac);
        var now = _clock.GetUtcNow();
        _keys[normalized.Sid] = new Entry(normalized, now, now.Add(Lifetime));
        return normalized;
    }

    public bool TryGet(string sid, out SessionKeys? keys)
    {
        keys = null;
        if (!_keys.TryGetValue(sid, out var entry))
            return false;

        if (entry.ExpiresAt <= _clock.GetUtcNow())
        {
            _keys.TryRemove(sid, out _);
            return false;
        }

        keys = entry.Keys;
        return true;
    }

    /// <summary>The login token these keys were issued to, or null when they are not bound to a user.</summary>
    public string? BoundUser(string sid) =>
        _keys.TryGetValue(sid, out var entry) && entry.ExpiresAt > _clock.GetUtcNow() ? entry.UserId : null;

    public bool TryResolve(ReadOnlySpan<byte> sid, out DiarkisKeySet? keys)
    {
        keys = null;
        if (sid.Length != 16 || !TryGet(Convert.ToHexString(sid).ToLowerInvariant(), out var entry) || entry is null)
            return false;
        keys = SecureEnvelope.FromHex(entry.Sid, entry.Aes, entry.Iv, entry.Mac);
        return true;
    }

}
