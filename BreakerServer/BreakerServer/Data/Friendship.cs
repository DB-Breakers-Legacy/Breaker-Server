namespace BreakerServer.Data;

public sealed class Friendship
{
    public long UserId { get; set; }
    public long FriendId { get; set; }
    public bool Favorite { get; set; }
}
