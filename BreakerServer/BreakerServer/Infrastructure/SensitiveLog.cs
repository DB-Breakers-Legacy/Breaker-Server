namespace BreakerServer.Infrastructure;

/// <summary>
/// What the logs may show of player data. A login userId token is also the account's HTTP credential
/// (<see cref="Authentication.AccountTokenService"/>), and game-message data carries SteamIDs, player names and other
/// players' tokens. By default logs show a user id's first 8 characters and only the length of data and binary dumps.
/// <c>BREAKER_LOG_SENSITIVE=1</c> logs them in full: for test servers whose harness reads ids and data from the log.
/// </summary>
public static class SensitiveLog
{
    public const string EnvironmentVariable = "BREAKER_LOG_SENSITIVE";

    public static bool Enabled { get; } = Environment.GetEnvironmentVariable(EnvironmentVariable) == "1";

    public static string Id(string? userId) =>
        userId is null ? string.Empty : Enabled || userId.Length <= 8 ? userId : userId[..8];

    public static string Data(string? data) =>
        Enabled ? data ?? string.Empty : $"({data?.Length ?? 0} chars)";

    public static string Hex(ReadOnlySpan<byte> bytes) =>
        Enabled ? Convert.ToHexString(bytes) : $"({bytes.Length} bytes)";
}
