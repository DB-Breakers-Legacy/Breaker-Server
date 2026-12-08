<#
.SYNOPSIS
  Sets up this PC to play on a self-hosted BreakerServer over Tailscale. Guide: docs\self-hosting.md

.DESCRIPTION
  Players start it with selfhost\join.cmd, the host with selfhost\host-setup.cmd. It asks for what it needs.
  Run it as yourself, not as administrator; only the firewall step asks for permission.

  1. Checks Tailscale, the game folder and the server (host: the .NET SDK and the server's data file).
  2. Backs up the saves to your user folder and compares every copied file with the original.
  3. Adds the firewall rules (set-tailscale-firewall.ps1).
  4. Keeps the original steam_api64.dll as steam_api64.dll.steam-original.bak and copies playtest\steam_api64.dll.
  5. Writes bin\BreakersRevived\steam_config.ini.

  Running it again is safe. A character belongs to one server AND one made-up SteamID, so the script keeps the
  SteamID per server: the same server gets the same SteamID again, a new server gets a new one. If the address is new,
  it asks whether it is still the same server.
  Undo: undo-game.ps1.

.EXAMPLE
  .\scripts\setup-game.ps1 -Server 100.101.102.103 -Name Goku
  .\scripts\setup-game.ps1 -Hosting -Name Goku
#>
[CmdletBinding()]
param(
    [switch]$Hosting,        # this PC also runs the server
    [string]$Server,         # the host's Tailscale address
    [string]$Name,           # player name: letters and numbers
    [string]$GameFolder,     # only if the game isn't found automatically
    [string]$SteamId,        # only to use one particular made-up SteamID
    [switch]$NeverPlayed     # don't ask when there are no saves to back up
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\selfhost-common.ps1"
$repo = Split-Path $PSScriptRoot -Parent

function Read-IniValue([string]$Path, [string]$Key) {
    if (-not (Test-Path -LiteralPath $Path)) { return '' }
    $line = Get-Content -LiteralPath $Path | Where-Object { $_ -match "^$Key=" } | Select-Object -First 1
    if ($line) { $line.Substring($Key.Length + 1).Trim() } else { '' }
}

function Install-ServerNeeds {
    if (-not (Find-DotnetSdk)) {
        $null = Read-Host 'The server needs the .NET SDK 10 from Microsoft. Press Enter to install it (Ctrl+C to stop)'
        if (Get-Command winget -ErrorAction SilentlyContinue) {
            & winget install --id Microsoft.DotNet.SDK.10 -e --source winget --accept-source-agreements --accept-package-agreements | Out-Host
        }
        if (-not (Find-DotnetSdk)) { throw 'The .NET SDK 10 was not installed. Install it from https://dotnet.microsoft.com/download and run this again.' }
    }
    Write-Host 'Building the server (the first time takes a minute or two) ...'
    & (Find-DotnetSdk) build "$repo\BreakerServer\BreakerServer\BreakerServer.csproj" --nologo -v quiet | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Building the server failed. If it is running, stop it first (Ctrl+C in its window).' }
}

function Backup-Saves {
    $files = @(Get-ChildItem -LiteralPath "$SaveData\Saved\SaveGames" -Recurse -File -Force -ErrorAction SilentlyContinue)
    if ($files.Count -eq 0) {
        if ($NeverPlayed) { return }
        Write-Host "No saves found in $SaveData." -ForegroundColor Yellow
        if ((Read-Host 'Have you ever played this game on this PC? (y/n)') -notmatch '^\s*n') {
            throw 'Then your saves should be there. Are you signed in to Windows as the user who plays? Ask for help before you go on.'
        }
        return
    }
    $backup = "$HOME\Breakers-save-backup-$(Get-Date -Format yyyyMMdd-HHmmss)"
    # The DLL's own backups are skipped: they are copies of the same saves.
    & robocopy $SaveData $backup /E /XD "$SaveData\Saved\BreakersRevived-save-backups" /R:2 /W:1 /NP /NFL /NDL /NJH /NJS | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "The save backup failed (robocopy $LASTEXITCODE)." }
    foreach ($file in $files) {
        $copy = $backup + $file.FullName.Substring($SaveData.Length)
        if (-not (Test-Path -LiteralPath $copy) -or (Get-FileHash -LiteralPath $copy).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
            throw "The save backup failed: $($file.Name) was not copied correctly."
        }
    }
    Write-Host "Saves backed up ($($files.Count) files): $backup" -ForegroundColor Green
}

$changed = $false
try {
    # ---- checks: nothing is changed until all of them pass
    Assert-GameClosed
    $myIp = Get-MyTailscaleIP
    $bin = Find-GameBin $GameFolder
    Write-Host "Game: $bin"
    $dll = "$bin\steam_api64.dll"; $original = "$dll.steam-original.bak"; $ours = "$repo\playtest\steam_api64.dll"
    if (-not (Test-OriginalDll $dll) -and -not (Test-OriginalDll $original)) {
        throw "The game's original steam_api64.dll is missing. In Steam: right-click the game > Properties > Installed Files > Verify integrity, then run this again."
    }
    try { [IO.File]::WriteAllText("$bin\breakers-write-test.tmp", ''); Remove-Item -LiteralPath "$bin\breakers-write-test.tmp" }
    catch { throw "No permission to change files in '$bin'. Right-click the .cmd file and choose Run as administrator." }

    if ($Hosting) {
        if ($Server -and $Server -ne $myIp) { throw "Don't combine -Hosting with another PC's address." }
        $Server = $myIp
        Assert-AdjustmentData "$repo\runtime-data\adjustmentdata.txt"
    } else {
        if (-not $Server) { $Server = (Read-Host "The host's Tailscale address (100.x.x.x)").Trim() }
        if (-not (Test-TailscaleIP $Server)) { throw "'$Server' is not a Tailscale address. The host sees the right one when the server starts." }
        try { $null = Invoke-RestMethod "http://${Server}:5000/health" -TimeoutSec 10 }
        catch { throw "The server at $Server doesn't answer. Is it running, are you in the host's Tailscale network, and did the host approve you?" }
        Write-Host "Server: $Server answers" -ForegroundColor Green
    }

    $ini = "$bin\BreakersRevived\steam_config.ini"
    $oldServer = Read-IniValue $ini 'backend_host'
    # Settings used with another server are kept next to the ini, so going back there finds the same character.
    $known = if ($oldServer -eq $Server) { $ini } else { "$bin\BreakersRevived\steam_config.$Server.ini" }
    # A Tailscale address can change. Then it is still the same server, and the character needs the same SteamID.
    if (-not $SteamId -and -not (Test-Path -LiteralPath $known) -and (Test-TailscaleIP $oldServer)) {
        Write-Host "You last played on the server at $oldServer."
        if ((Read-Host "Is $Server that same server, with a new address? (y/n)") -match '^\s*y') { $known = $ini }
    }
    if (-not $Name) {
        $oldName = Read-IniValue $known 'persona'
        $Name = (Read-Host "Your player name, letters and numbers$(if ($oldName) { " (Enter = $oldName)" })").Trim()
        if (-not $Name) { $Name = $oldName }
    }
    if ($Name -notmatch '^[A-Za-z0-9]{1,16}$') { throw 'The player name must be 1 to 16 letters and numbers, without spaces.' }
    if (-not $SteamId) { $SteamId = Read-IniValue $known 'steamid' }
    # Made up, in steps of 10 because the DLL adds the number of the running game copy. The range starts after the
    # ids used by the team's test accounts (7656119990000xxxx).
    if (-not $SteamId) { $SteamId = [string](76561199900010000 + 10 * [long](Get-Random -Maximum 9998000)) }
    if ($SteamId -notmatch '^765611999\d{8}$') { throw "'$SteamId' is not a made-up SteamID (765611999 and 8 more digits). Never use your real one: you could lose your character." }
    if ($Hosting) { Install-ServerNeeds }

    # ---- changes
    Backup-Saves
    $exe = "$bin\$GameProcess.exe"
    Invoke-FirewallScript (@('-GameExe', "`"$exe`"", '-BlockGameOutbound') + @(if ($Hosting) { '-Server' }))
    $changed = $true

    # Also right after a Steam update or repair, which puts a (newer) original back.
    if (Test-OriginalDll $dll) { Move-Item -LiteralPath $dll $original -Force }
    Copy-Item -LiteralPath $ours $dll -Force

    New-Item -ItemType Directory -Force "$bin\BreakersRevived" | Out-Null
    if ($oldServer -and $oldServer -ne $Server) { Copy-Item -LiteralPath $ini "$bin\BreakersRevived\steam_config.$($oldServer -replace '[^\w.-]', '_').ini" -Force }
    # discovery_targets is only for the emulated Steam lobby list. Online Match gets the players' addresses from the
    # server, so nobody has to exchange addresses.
    $set = [ordered]@{ persona = $Name; steamid = $SteamId; backend_host = $Server; custom_server = $Server; bind_address = $myIp
                       discovery_targets = $Server; allowed_networks = '127.0.0.0/8,100.64.0.0/10' }
    $lines = Get-Content -LiteralPath "$repo\steam_config.ini.example" | ForEach-Object {
        $key = ($_ -split '=')[0]
        if ($set.Contains($key)) { "$key=$($set[$key])" } else { $_ }
    }
    $lines | Set-Content -LiteralPath $ini -Encoding ascii
    foreach ($key in $set.Keys) { if ((Read-IniValue $ini $key) -ne $set[$key]) { throw "$key was not written to $ini." } }

    Write-Host ''
    Write-Host 'READY' -ForegroundColor Green
    if ($Hosting) { Write-Host 'Next: start the server with host-start.cmd, then start the game.' }
    Write-Host "Start the game with this file, not from Steam: $exe"
} catch {
    Write-Host ''
    Write-Host "STOPPED: $($_.Exception.Message)" -ForegroundColor Red
    if ($changed) { Write-Host 'The setup is only half done. Run it again, or run undo.cmd to go back to the normal game.' -ForegroundColor Yellow }
    else { Write-Host 'Your game was not changed.' }
    exit 1
}
