<#
.SYNOPSIS
  Back to the normal game after setup-game.ps1. Guide: docs\self-hosting.md

.DESCRIPTION
  Default (selfhost\undo.cmd): puts the original steam_api64.dll back and removes the firewall rules.
  bin\BreakersRevived stays, so setting up again later finds the same character.

  -RestoreSaves (selfhost\restore-saves.cmd): puts a save backup made by setup-game.ps1 back. Normally not needed:
  the made-up SteamID has its own save folder. Nothing is deleted: the current folder is renamed and kept.
#>
[CmdletBinding()]
param([switch]$RestoreSaves, [string]$Backup, [string]$GameFolder)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\selfhost-common.ps1"

try {
    Assert-GameClosed
    if ($RestoreSaves) {
        if (-not $Backup) {
            $all = @(Get-ChildItem -LiteralPath $HOME -Directory -Filter 'Breakers-save-backup-*' | Sort-Object Name)
            if ($all.Count -eq 0) { throw "No save backups found in $HOME." }
            Write-Host 'Save backups, oldest first:'
            for ($i = 0; $i -lt $all.Count; $i++) { Write-Host "  $($i + 1)  $($all[$i].Name)" }
            $n = 0
            if (-not [int]::TryParse((Read-Host 'Number of the backup to restore'), [ref]$n) -or $n -lt 1 -or $n -gt $all.Count) { throw 'That is not one of the numbers.' }
            $Backup = $all[$n - 1].FullName
        }
        if (-not (Test-Path -LiteralPath "$Backup\Saved\SaveGames")) { throw "'$Backup' is not a save backup." }
        if (Test-Path -LiteralPath $SaveData) {
            $kept = "$(Split-Path $SaveData -Leaf) before restore $(Get-Date -Format yyyyMMdd-HHmmss)"
            Rename-Item -LiteralPath $SaveData $kept
            Write-Host "The current saves are kept as '$kept' in $(Split-Path $SaveData -Parent)."
        }
        Copy-Item -LiteralPath $Backup $SaveData -Recurse -Force
        Write-Host "Saves restored from $Backup" -ForegroundColor Green
        return
    }

    $bin = Find-GameBin $GameFolder
    $dll = "$bin\steam_api64.dll"; $original = "$dll.steam-original.bak"
    if (Test-OriginalDll $dll) {
        Write-Host 'The original steam_api64.dll is already in place.'
    } elseif (Test-OriginalDll $original) {
        Move-Item -LiteralPath $original $dll -Force
        Write-Host 'The original steam_api64.dll is back.'
    } else {
        Invoke-FirewallScript @('-Remove')
        throw 'The firewall rules are gone, but the original steam_api64.dll was not found. In Steam: right-click the game > Properties > Installed Files > Verify integrity.'
    }
    Invoke-FirewallScript @('-Remove')
    Write-Host 'DONE. Start the game from Steam as usual.' -ForegroundColor Green
} catch {
    Write-Host "STOPPED: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
