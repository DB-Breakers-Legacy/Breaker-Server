using System.Collections.Concurrent;

namespace BreakerServer.Services;

public sealed class PlayerPresence
{
    private readonly ConcurrentDictionary<string, string> _sessions = new(StringComparer.Ordinal);

    public void Open(string session, string userId) => _sessions[session] = userId;

    public void Close(string session) => _sessions.TryRemove(session, out _);

    public bool IsOnline(string userId) => _sessions.Values.Contains(userId);
}
