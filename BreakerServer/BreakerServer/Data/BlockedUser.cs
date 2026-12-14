namespace BreakerServer.Data;

public sealed class BlockedUser
{
    public long UserId { get; set; }
    public long BlockedId { get; set; }
}
