using System.Security.Cryptography;
using BreakerServer.Authentication;
using BreakerServer.Data;
using BreakerServer.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace BreakerServer.Services;

// list type 1 is your friends and 2 is requests people sent you (FUN_1404fb210 / FUN_1404fb3b0)
public sealed class FriendService(BreakerDbContext db, AccountTokenService tokens, PlayerPresence presence)
{
    public const int Friends = 1;
    public const int Requests = 2;
    private const int Steam = 3;
    private const int Failed = 1;
    private const string CodeLetters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public async Task<object?[]> ListAsync(long userId, int type, int count, int start, CancellationToken ct)
    {
        var entries = new List<(long Id, bool Favorite)>();
        if (type == Friends)
            entries.AddRange((await db.Friendships.Where(x => x.UserId == userId).ToListAsync(ct))
                .OrderByDescending(x => x.Favorite).ThenByDescending(x => Online(x.FriendId)).ThenBy(x => x.FriendId)
                .Select(x => (x.FriendId, x.Favorite)));
        else if (type == Requests)
            entries.AddRange((await db.FriendRequests
                    .Where(x => x.ToUserId == userId &&
                                !db.BlockedUsers.Any(b => b.UserId == userId && b.BlockedId == x.FromUserId))
                    .OrderBy(x => x.SentAt).ToListAsync(ct))
                .Select(x => (x.FromUserId, false)));

        var page = entries.Skip(start).Take(count).ToList();
        var profiles = await ProfilesAsync(page.Select(x => x.Id), ct);
        var records = page.Select(x => FriendRecord(x.Id, profiles[x.Id], x.Favorite)).ToArray();
        return [0, type, entries.Count, records];
    }

    public async Task SendRequestAsync(long userId, long targetId, CancellationToken ct)
    {
        if (targetId == userId ||
            !await db.PatrollerUsers.AnyAsync(x => x.UserId == targetId, ct) ||
            await db.Friendships.AnyAsync(x => x.UserId == userId && x.FriendId == targetId, ct) ||
            await db.BlockedUsers.AnyAsync(x =>
                (x.UserId == userId && x.BlockedId == targetId) || (x.UserId == targetId && x.BlockedId == userId), ct))
            return;

        if (await db.FriendRequests.FindAsync([targetId, userId], ct) is not null)
        {
            await AcceptAsync(userId, targetId, ct);
            return;
        }

        if (await db.FriendRequests.FindAsync([userId, targetId], ct) is null)
            db.FriendRequests.Add(new FriendRequest { FromUserId = userId, ToUserId = targetId, SentAt = DateTime.UtcNow });
        await db.SaveChangesAsync(ct);
    }

    public async Task AcceptAsync(long userId, long fromId, CancellationToken ct)
    {
        var request = await db.FriendRequests.FindAsync([fromId, userId], ct);
        if (request is null) return;

        db.FriendRequests.RemoveRange(db.FriendRequests.Where(x =>
            (x.FromUserId == fromId && x.ToUserId == userId) || (x.FromUserId == userId && x.ToUserId == fromId)));
        if (await db.Friendships.FindAsync([userId, fromId], ct) is null)
            db.Friendships.Add(new Friendship { UserId = userId, FriendId = fromId });
        if (await db.Friendships.FindAsync([fromId, userId], ct) is null)
            db.Friendships.Add(new Friendship { UserId = fromId, FriendId = userId });
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(long userId, long otherId, int type, CancellationToken ct)
    {
        if (type == Requests)
            db.FriendRequests.RemoveRange(db.FriendRequests.Where(x => x.FromUserId == otherId && x.ToUserId == userId));
        else
            RemoveFriendship(userId, otherId);
        await db.SaveChangesAsync(ct);
    }

    public async Task SetFavoritesAsync(long userId, IEnumerable<(long FriendId, bool Favorite)> changes, CancellationToken ct)
    {
        foreach (var (friendId, favorite) in changes)
        {
            var friendship = await db.Friendships.FindAsync([userId, friendId], ct);
            if (friendship is not null) friendship.Favorite = favorite;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task BlockAsync(long userId, IEnumerable<long> targetIds, CancellationToken ct)
    {
        foreach (var targetId in targetIds.Where(x => x != userId).Distinct())
        {
            if (await db.BlockedUsers.FindAsync([userId, targetId], ct) is null)
                db.BlockedUsers.Add(new BlockedUser { UserId = userId, BlockedId = targetId });
            RemoveFriendship(userId, targetId);
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task UnblockAsync(long userId, long targetId, CancellationToken ct)
    {
        db.BlockedUsers.RemoveRange(db.BlockedUsers.Where(x => x.UserId == userId && x.BlockedId == targetId));
        await db.SaveChangesAsync(ct);
    }

    public async Task<object?[]> BlockListAsync(long userId, int count, int start, CancellationToken ct)
    {
        var blocked = await db.BlockedUsers.Where(x => x.UserId == userId)
            .OrderBy(x => x.BlockedId).Select(x => x.BlockedId).ToListAsync(ct);
        var page = blocked.Skip(start).Take(count).ToList();
        var profiles = await ProfilesAsync(page, ct);
        var records = page.Select(id => new object?[]
            { id.ToString(), profiles[id].Name, id.ToString(), profiles[id].PlatformName, Steam }).ToArray();
        return [0, blocked.Count, records];
    }

    public async Task<object?[]> CodeAsync(long userId, CancellationToken ct)
    {
        var code = await db.FriendCodes.SingleOrDefaultAsync(x => x.UserId == userId, ct);
        if (code is null)
        {
            code = new FriendCode { UserId = userId, Code = await NewCodeAsync(ct) };
            db.FriendCodes.Add(code);
            await db.SaveChangesAsync(ct);
        }

        var uses = await db.PatrollerUsers.CountAsync(x => x.EnteredFriendCode == code.Code, ct);
        return [0, code.Code, string.Empty, uses];
    }

    // entering someones code also sends them a friend request so they can add you back from there
    public async Task<object?[]> EnterCodeAsync(PatrollerUser user, string text, CancellationToken ct)
    {
        var entered = text.Trim().ToUpperInvariant();
        var code = await db.FriendCodes.FindAsync([entered], ct);
        if (code is null || code.UserId == user.UserId || user.EnteredFriendCode.Length > 0)
            return [Failed, string.Empty, Array.Empty<object?>()];

        user.EnteredFriendCode = code.Code;
        await db.SaveChangesAsync(ct);
        await SendRequestAsync(user.UserId, code.UserId, ct);
        return [0, code.Code, Array.Empty<object?>()];
    }

    private void RemoveFriendship(long userId, long otherId) =>
        db.Friendships.RemoveRange(db.Friendships.Where(x =>
            (x.UserId == userId && x.FriendId == otherId) || (x.UserId == otherId && x.FriendId == userId)));

    private sealed record Profile(string Name, string PlatformName, string Avatar);

    private async Task<Dictionary<long, Profile>> ProfilesAsync(IEnumerable<long> ids, CancellationToken ct)
    {
        var wanted = ids.ToList();
        var profiles = await db.PatrollerUsers.Where(x => wanted.Contains(x.UserId))
            .ToDictionaryAsync(x => x.UserId, x => new Profile(x.Name, x.PlatformName, x.Avatar), ct);
        foreach (var id in wanted) profiles.TryAdd(id, new Profile(string.Empty, string.Empty, string.Empty));
        return profiles;
    }

    private bool Online(long id) => presence.IsOnline(tokens.TokenFor(id));

    // [userId, name, platform, platform id, steam name, online, ?, avatar, favorite]
    // platform id goes thru stoull in FUN_1405a1400 so it has to be a number, its the SteamID here same as userId
    private object?[] FriendRecord(long id, Profile profile, bool favorite) =>
        [id.ToString(), profile.Name, Steam, id.ToString(), profile.PlatformName, Online(id) ? 1 : 0, 1, profile.Avatar,
            favorite ? 1 : 0];

    private async Task<string> NewCodeAsync(CancellationToken ct)
    {
        while (true)
        {
            var code = new string(Enumerable.Range(0, 8)
                .Select(_ => CodeLetters[RandomNumberGenerator.GetInt32(CodeLetters.Length)]).ToArray());
            if (await db.FriendCodes.FindAsync([code], ct) is null) return code;
        }
    }
}
