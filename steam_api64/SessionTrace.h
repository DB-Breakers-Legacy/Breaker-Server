#pragma once

// Log-only runtime trace of the game's Diarkis room events and its P2P session (CSessionDiarkis) for the E0 hill-climb
// (2026-11-30). Off unless steam_config.ini has session_trace=1. Game build Ver.1.9.1.002 (exe SHA-256 0487965...),
// addresses from rea/Ghidra in the breakers-re VM; the hooks only read and log, then call the original.
namespace SessionTrace
{
    bool Init();
}
