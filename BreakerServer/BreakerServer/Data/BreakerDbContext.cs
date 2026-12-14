using Microsoft.EntityFrameworkCore;

namespace BreakerServer.Data;

public sealed class BreakerDbContext(DbContextOptions<BreakerDbContext> options) : DbContext(options)
{
    public DbSet<PatrollerUser> PatrollerUsers => Set<PatrollerUser>();
    public DbSet<MessageBot> MessageBots => Set<MessageBot>();
    public DbSet<Friendship> Friendships => Set<Friendship>();
    public DbSet<FriendRequest> FriendRequests => Set<FriendRequest>();
    public DbSet<BlockedUser> BlockedUsers => Set<BlockedUser>();
    public DbSet<FriendCode> FriendCodes => Set<FriendCode>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PatrollerUser>().HasKey(x => x.UserId);
        modelBuilder.Entity<MessageBot>().HasKey(x => x.MessageId);
        modelBuilder.Entity<MessageBot>().Property(x => x.MessageId).HasMaxLength(32);
        modelBuilder.Entity<Friendship>().HasKey(x => new { x.UserId, x.FriendId });
        modelBuilder.Entity<FriendRequest>().HasKey(x => new { x.FromUserId, x.ToUserId });
        modelBuilder.Entity<BlockedUser>().HasKey(x => new { x.UserId, x.BlockedId });
        modelBuilder.Entity<FriendCode>().HasKey(x => x.Code);
        modelBuilder.Entity<FriendCode>().HasIndex(x => x.UserId).IsUnique();
    }
}
