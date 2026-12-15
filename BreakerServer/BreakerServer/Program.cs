using BreakerServer.Authentication;
using BreakerServer.Configuration;
using BreakerServer.Data;
using BreakerServer.Endpoints;
using BreakerServer.Infrastructure;
using BreakerServer.Network;
using BreakerServer.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options =>
    options.Limits.MaxRequestBodySize = MessagePackHttp.MaxBodyBytes);

builder.Services.AddOptions<BreakerOptions>()
    .Bind(builder.Configuration.GetSection(BreakerOptions.SectionName))
    .PostConfigure(options =>
        options.StunPorts = options.StunPorts.Length == 0 ? [3478, 3479] : options.StunPorts.Distinct().ToArray())
    .Validate(HasValidDiarkisKeys, "Breaker Diarkis keys are optional, but if any is set all four must be hexadecimal strings with valid lengths.")
    .Validate(options => options.BattleResultKey.Length == 0
            || (options.BattleResultKey.Length == 32 && options.BattleResultKey.All(char.IsAsciiHexDigit)),
        "Breaker:BattleResultKey must be empty or 32 hexadecimal digits.")
    .Validate(options => System.Net.IPAddress.TryParse(options.BindAddress, out _),
        "Breaker:BindAddress must be an IP address (127.0.0.1, this PC's Tailscale IP, or 0.0.0.0 for every interface).")
    .Validate(options => options.CasualMatchmaking.ToLowerInvariant() is "bots" or "players",
        "Breaker:CasualMatchmaking must be \"bots\" or \"players\".")
    .Validate(options => options.MatchSize is >= 1 and <= 8
            && options.MinHumans >= 1 && options.MinHumans <= options.MatchSize
            && double.IsFinite(options.FillAfterSeconds) && options.FillAfterSeconds is >= 0 and <= 86400,
        "Breaker:MatchSize must be 1-8, Breaker:MinHumans 1-MatchSize, Breaker:FillAfterSeconds 0-86400.")
    .ValidateOnStart();
builder.Services.AddDbContext<BreakerDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("Breaker") ?? "Data Source=breaker.db"));
builder.Services.AddSingleton<ResponseCatalog>();
builder.Services.AddSingleton<StarterDataStore>();
builder.Services.AddSingleton<SessionTokenService>();
builder.Services.AddSingleton<SessionKeyRegistry>();
builder.Services.AddSingleton<MatchmakingCoordinator>();
builder.Services.AddSingleton<ConnectionRoomCoordinator>();
builder.Services.AddSingleton<AuthSessionRegistry>();
builder.Services.AddSingleton<AccountTokenService>();
builder.Services.AddSingleton<PlayerPresence>();
// Two listeners of the same class: AddHostedService would keep only the first registration
// (it de-duplicates by implementation type), so the session listener on UdpSessionPort never started.
builder.Services.AddSingleton<IHostedService>(services => new DiarkisUdpService(
    services.GetRequiredService<IOptions<BreakerOptions>>(),
    services.GetRequiredService<ILogger<DiarkisUdpService>>(),
    sessionListener: false,
    sessionKeys: services.GetRequiredService<SessionKeyRegistry>(),
    coordinator: services.GetRequiredService<MatchmakingCoordinator>(),
    presence: services.GetRequiredService<PlayerPresence>()));
builder.Services.AddSingleton<IHostedService>(services => new DiarkisUdpService(
    services.GetRequiredService<IOptions<BreakerOptions>>(),
    services.GetRequiredService<ILogger<DiarkisUdpService>>(),
    sessionListener: true,
    sessionKeys: services.GetRequiredService<SessionKeyRegistry>(),
    connectionRooms: services.GetRequiredService<ConnectionRoomCoordinator>(),
    presence: services.GetRequiredService<PlayerPresence>()));
builder.Services.AddHostedService<StunUdpService>();
builder.Services.AddScoped<ApiResponseService>();
builder.Services.AddScoped<AccountService>();
builder.Services.AddScoped<FriendService>();
builder.Services.AddScoped<OfficialSaveImporter>();
builder.Services.AddScoped<UserAuthService>();
builder.Services.AddScoped<RequestIdentityResolver>();

var app = builder.Build();
app.UseMiddleware<BadRequestMiddleware>();
app.UseMiddleware<RequestTraceMiddleware>();
app.UseMiddleware<CdnHeadersMiddleware>();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<BreakerDbContext>();
    db.Database.EnsureCreated();
    DatabaseUpgrade.Run(db);
}

app.MapGet("/health", () => Results.Ok(new
{
    service = "Breaker-Server",
    status = "ok",
    mode = "local-emulation"
}));

app.MapGet("/emulation/status", (Microsoft.Extensions.Options.IOptions<BreakerOptions> options) => Results.Ok(new
{
    backend = options.Value.BackendBaseUrl,
    udp = new { host = options.Value.UdpHost, port = options.Value.UdpPort, sessionPort = options.Value.UdpSessionPort },
    stun = new { host = options.Value.StunHost, ports = options.Value.StunPorts }
}));

app.MapBreakerApi();
app.Run();

static bool HasValidDiarkisKeys(BreakerOptions options)
{
    if (!options.HasAnyDiarkisKey)
        return true;  // fresh keys per session
    try
    {
        BreakerServer.Protocol.Diarkis.SecureEnvelope.FromHex(
            options.DiarkisSidKey,
            options.DiarkisAesKey,
            options.DiarkisIvKey,
            options.DiarkisHashKey);
        return true;
    }
    catch (Exception ex) when (ex is FormatException or InvalidOperationException)
    {
        return false;
    }
}

public partial class Program;
