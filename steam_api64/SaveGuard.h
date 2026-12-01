#pragma once

#include <cstdint>

// Protects players' saves (tracker G5a, 2026-11-30). The game picks its save folder from the SteamID this DLL reports,
// and a BreakerServer login id is never the official one, so a real SteamID in steam_config.ini would make the game
// treat the player's official save as someone else's and start character creation over it.
//  1. Refuse: if the SteamID the DLL plays as belongs to a Steam account known on this PC (Steam's registry keys or
//     loginusers.vdf), log it, close the game at once (before it reads a save) and open an explanation in Notepad.
//  2. Back up: copy the whole SaveGames folder to Saved\BreakersRevived-save-backups\<time> at every start and keep
//     the newest save_backup_keep (default 10). save_backup=0 turns the copy off; the refusal cannot be turned off.
// Runs on the DLL's setup thread right after the Steam emulator parts, seconds before the game reads a save.
namespace SaveGuard
{
    void Run(std::uint64_t steamId);
}
