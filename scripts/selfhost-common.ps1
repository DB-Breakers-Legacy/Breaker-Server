# Helpers shared by setup-game.ps1, undo-game.ps1 and start-breaker-server.ps1. Dot-sourced.

# No first-run text from .NET, and no HTTPS development certificate: the server uses plain HTTP inside the tailnet.
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'

$GameProcess = 'DRAGON BALL THE BREAKERS'
$SaveData = Join-Path $env:LOCALAPPDATA 'BANDAI NAMCO Entertainment\DRAGON BALL THE BREAKERS'

function Get-MyTailscaleIP {
    $cmd = Get-Command tailscale -ErrorAction SilentlyContinue
    $exe = if ($cmd) { $cmd.Source } else { "$env:ProgramFiles\Tailscale\tailscale.exe" }
    if (-not (Test-Path -LiteralPath $exe)) { throw 'Tailscale is not installed. Get it from https://tailscale.com/download and sign in.' }
    # `tailscale ip` still prints the address while Tailscale is off, so ask Windows whether it is really in use.
    $ErrorActionPreference = 'Continue'
    $ip = "$(@(& $exe ip -4 2>$null)[0])".Trim()
    if (-not (Test-TailscaleIP $ip) -or -not (Get-NetIPAddress -AddressFamily IPv4 -IPAddress $ip -ErrorAction SilentlyContinue)) {
        throw 'Tailscale is not connected. Open the Tailscale app, sign in, and try again.'
    }
    $ip
}

function Test-TailscaleIP([string]$Address) {
    $ip = $null
    if ($Address -notmatch '^\d+\.\d+\.\d+\.\d+$' -or -not [Net.IPAddress]::TryParse($Address, [ref]$ip)) { return $false }
    $b = $ip.GetAddressBytes()
    $b[0] -eq 100 -and $b[1] -ge 64 -and $b[1] -le 127
}

# The game's bin folder: -GameFolder if given, else every Steam library on this PC, else ask.
function Find-GameBin([string]$GameFolder) {
    $name = 'DRAGON BALL THE BREAKERS'
    $candidates = @()
    if ($GameFolder) {
        $candidates += $GameFolder
    } else {
        $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
        if ($steam) {
            $candidates += "$steam\steamapps\common\$name"
            $vdf = "$steam\steamapps\libraryfolders.vdf"
            if (Test-Path -LiteralPath $vdf) {
                $candidates += Get-Content -LiteralPath $vdf -Encoding UTF8 | Where-Object { $_ -match '^\s*"path"\s+"(.+)"' } |
                    ForEach-Object { ($Matches[1] -replace '\\\\', '\') + "\steamapps\common\$name" }
            }
        }
    }
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath "$c\bin\$name.exe") { return (Resolve-Path -LiteralPath "$c\bin").ProviderPath }
    }
    if ($GameFolder) { throw "The game is not in '$GameFolder'." }
    Write-Host 'The game was not found automatically. In Steam, right-click the game > Manage > Browse local files,'
    Write-Host 'and copy the path from the address bar.'
    Find-GameBin ((Read-Host 'Game folder') -replace '"', '').Trim()
}

function Assert-GameClosed {
    if (Get-Process $GameProcess -ErrorAction SilentlyContinue) { throw 'The game is running. Close it and try again.' }
}

# The original steam_api64.dll is signed by Valve; ours is not signed.
function Test-OriginalDll([string]$Path) {
    (Test-Path -LiteralPath $Path) -and (Get-AuthenticodeSignature -LiteralPath $Path).SignerCertificate.Subject -match 'O=Valve'
}

# Runs set-tailscale-firewall.ps1 as administrator. Only this part is elevated: everything else has to run as the
# player, because the saves are in the player's own Windows profile.
function Invoke-FirewallScript([string[]]$Arguments) {
    $list = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSScriptRoot\set-tailscale-firewall.ps1`"") + $Arguments
    $start = @{ FilePath = 'powershell.exe'; ArgumentList = $list; Wait = $true; PassThru = $true }
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if ($admin) { $start.NoNewWindow = $true } else {
        Write-Host 'Windows now asks for permission to change the firewall: click Yes.' -ForegroundColor Yellow
        $start.Verb = 'RunAs'
    }
    try { $p = Start-Process @start } catch { throw 'The firewall step was not allowed. Run this again and click Yes when Windows asks.' }
    if ($p.ExitCode -ne 0) { throw "The firewall step failed (exit code $($p.ExitCode))." }
}

# dotnet.exe with an SDK 10, or nothing. Looks in Program Files too: right after an install PATH is still the old one.
function Find-DotnetSdk {
    $ErrorActionPreference = 'Continue'
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    foreach ($exe in @(if ($cmd) { $cmd.Source }) + "$env:ProgramFiles\dotnet\dotnet.exe") {
        if ((Test-Path -LiteralPath $exe) -and (@(& $exe --list-sdks 2>$null) -match '^10\.')) { return $exe }
    }
}

# Matchmaking needs the captured battle data, otherwise the client says "game data contains old data".
function Assert-AdjustmentData([string]$Path) {
    $folder = Split-Path $Path -Parent
    if (-not (Test-Path -LiteralPath $Path)) { throw "Missing $Path. It is not in the repository: ask the team for it (see runtime-data\README.md)." }
    $expected = (Get-Content -LiteralPath "$folder\runtime-data.sha256" | Where-Object { $_ -match '  adjustmentdata\.txt$' }).Substring(0, 64)
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $expected) { throw "$Path is damaged or the wrong version. Ask the team for it again." }
}