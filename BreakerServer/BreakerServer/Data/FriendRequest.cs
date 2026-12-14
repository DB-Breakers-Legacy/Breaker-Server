namespace BreakerServer.Data;

public sealed class FriendRequest
{
    public long FromUserId { get; set; }
    public long ToUserId { get; set; }
    public DateTime SentAt { get; set; }
}
