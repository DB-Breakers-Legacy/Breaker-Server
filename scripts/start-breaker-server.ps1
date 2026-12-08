# Starts BreakerServer from source for local development (dotnet run). Paths are relative to the repo.
#   powershell -ExecutionPolicy Bypass -File scripts\start-breaker-server.ps1 [-SelfHost] [-Players <2-8>] [-TailscaleIP <100.x>] [-Capture] [-StunDebug] [-CustomNews]
# Hosting a game for friends (selfhost\host-start.cmd, docs\self-hosting.md): -SelfHost finds this PC's Tailscale address,
# asks for the number of players and also writes the output to runtime-data\logs.
# -Players <n>: casual matchmaking with real players; a match starts when exactly n people are searching.
# Default: listens on 127.0.0.1 only (this PC). -TailscaleIP <this PC's `tailscale ip -4`>: also listens on that
# Tailscale address (never 0.0.0.0) and tells clients to use it, so another player on your tailnet can connect.
# For reviewed, reproducible builds run in a hardened container, use the breakers-sandbox tooling instead
# (run\Start-BreakerServer.ps1).
param([switch]$SelfHost, [ValidateRange(2, 8)][int]$Players, [string]$TailscaleIP, [switch]$Capture, [switch]$StunDebug, [switch]$CustomNews)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
. "$PSScriptRoot\selfhost-common.ps1"
$data = Join-Path $repo 'runtime-data'      # not committed; see runtime-data\README.md

trap { Write-Host "STOPPED: $($_.Exception.Message)" -ForegroundColor Red; exit 1 }
if (Get-NetTCPConnection -LocalPort 5000 -State Listen -ErrorAction SilentlyContinue) { throw 'Port 5000 is already in use. Is the server already running in another window?' }
$dotnet = Find-DotnetSdk
if (-not $dotnet) { throw 'The .NET SDK 10 is not installed. Run selfhost\host-setup.cmd, or: winget install Microsoft.DotNet.SDK.10' }
if ($SelfHost) {
    if (-not $TailscaleIP) { $TailscaleIP = Get-MyTailscaleIP }
    while (-not $Players) {
        $answer = (Read-Host 'How many people are playing, you included? (2-8)').Trim()
        if ($answer -match '^[2-8]$') { $Players = [int]$answer }
    }
}

# Listen scope. Every variable is set on each run so a previous -TailscaleIP run in this shell can't linger.
$hostIp = '127.0.0.1'
if ($TailscaleIP) {
    $ip = $null
    if (-not [Net.IPAddress]::TryParse($TailscaleIP, [ref]$ip) -or $ip.AddressFamily -ne 'InterNetwork') { throw "-TailscaleIP '$TailscaleIP' is not an IPv4 address." }
    $b = $ip.GetAddressBytes()
    if (-not ($b[0] -eq 100 -and $b[1] -ge 64 -and $b[1] -le 127)) { throw "-TailscaleIP $TailscaleIP is outside 100.64.0.0/10 (Tailscale's range). Refusing to listen on it." }
    if (-not (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object IPAddress -eq $TailscaleIP)) { throw "$TailscaleIP is not assigned to this PC. Is Tailscale connected? (tailscale ip -4)" }
    $hostIp = $TailscaleIP
}
$env:Urls = if ($TailscaleIP) { "http://127.0.0.1:5000;http://${TailscaleIP}:5000" } else { 'http://127.0.0.1:5000' }
$env:Breaker__BindAddress = $hostIp
foreach ($k in 'UdpHost', 'StunHost', 'AdvertisedHost', 'EnvHost', 'PrdHost') { Set-Item "env:Breaker__$k" $hostIp }
$env:Breaker__BackendBaseUrl = "http://${hostIp}:5000"

# Diarkis session keys: unset on purpose -> fresh random keys per session (like the official server).
Remove-Item Env:Breaker__DiarkisIvKey, Env:Breaker__DiarkisAesKey, Env:Breaker__DiarkisSidKey, Env:Breaker__DiarkisHashKey -ErrorAction SilentlyContinue

$adjust = Join-Path $data 'adjustmentdata.txt'
Assert-AdjustmentData $adjust
$env:Breaker__AdjustmentDataPath = $adjust

if ($Players) {
    $env:Breaker__CasualMatchmaking = 'players'
    $env:Breaker__MatchSize = $Players
    $env:Breaker__MinHumans = $Players
    $env:Breaker__FillWithBots = 'false'
}
# Optional: real match scores. Without the key every player gets the same base score.
$scoreKey = Join-Path $data 'battle-result-key.txt'
if (Test-Path -LiteralPath $scoreKey) { $env:Breaker__BattleResultKey = (Get-Content -LiteralPath $scoreKey -Raw).Trim() }

# Official save imports: drop <steamId>.json here (see docs\migrating-official-saves.md).
$env:Breaker__ImportDir = Join-Path $data 'save-imports'
New-Item -ItemType Directory -Force $env:Breaker__ImportDir | Out-Null

if ($StunDebug) { ${env:Logging__LogLevel__BreakerServer.Network.StunUdpService} = 'Debug' }
if ($CustomNews) {
    $env:Breaker__NewsImageUrl  = 'https://d1bwv3qlbl0wno.cloudfront.net/tss/025348/0/legacy-news-test-05-niko.png'
    $env:Breaker__NewsImageFile = Join-Path $data 'news\legacy-news-test-05-niko.png'
}
if ($Capture) { $env:BREAKER_CAPTURE_DIR = Join-Path $data "captures\$(Get-Date -Format 'yyyyMMdd-HHmmss')" }

Write-Host "Starting server: $env:Urls, UDP/STUN on $hostIp (fresh Diarkis keys per session) ..."
$project = Join-Path $repo 'BreakerServer\BreakerServer\BreakerServer.csproj'
if (-not $SelfHost) { & $dotnet run --project $project; return }

$log = Join-Path $data "logs\server-$(Get-Date -Format 'yyyyMMdd-HHmmss').log"
New-Item -ItemType Directory -Force (Split-Path $log -Parent) | Out-Null
Write-Host ''
Write-Host "  Your server address:  $hostIp   (send this to your friends)" -ForegroundColor Green
Write-Host "  A match starts when exactly $Players people are searching, one of them as the Raider."
Write-Host '  The server is ready at the line "Now listening on". Keep this window open while you play; Ctrl+C stops it.'
Write-Host '  Don''t click inside this window: selecting text can pause the server (Esc resumes it).'
Write-Host "  Log: $log"
Write-Host ''
& $dotnet run --project $project | Tee-Object -FilePath $log
