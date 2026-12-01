#include "SaveGuard.h"

#include "Logger.h"
#include "SteamConfig.h"

#include <Windows.h>
#include <algorithm>
#include <cctype>
#include <chrono>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <set>
#include <sstream>
#include <string>
#include <system_error>
#include <vector>

namespace fs = std::filesystem;

namespace
{
    std::uint32_t AccountId(std::uint64_t steamId) { return static_cast<std::uint32_t>(steamId & 0xFFFFFFFFull); }

    // Account ids of the Steam users this PC knows: HKCU\Software\Valve\Steam\Users\<account id> (one key per user
    // who signed in) and ActiveProcess\ActiveUser (the signed-in user, 0 when none).
    void ReadRegistryAccounts(std::set<std::uint32_t>& out)
    {
        HKEY users = nullptr;
        if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Valve\\Steam\\Users", 0, KEY_READ, &users) == ERROR_SUCCESS)
        {
            wchar_t name[64];
            for (DWORD i = 0;; ++i)
            {
                DWORD length = 64;
                if (RegEnumKeyExW(users, i, name, &length, nullptr, nullptr, nullptr, nullptr) != ERROR_SUCCESS)
                    break;
                const unsigned long long id = wcstoull(name, nullptr, 10);
                if (id > 0 && id <= 0xFFFFFFFFull)
                    out.insert(static_cast<std::uint32_t>(id));
            }
            RegCloseKey(users);
        }

        DWORD active = 0, size = sizeof(active);
        if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\Valve\\Steam\\ActiveProcess", L"ActiveUser", RRF_RT_REG_DWORD,
                         nullptr, &active, &size) == ERROR_SUCCESS && active != 0)
            out.insert(active);
    }

    // SteamID64s in <Steam>\config\loginusers.vdf (every account that signed in to Steam on this PC).
    void ReadLoginUsers(std::set<std::uint32_t>& out)
    {
        wchar_t path[MAX_PATH];
        DWORD size = sizeof(path);
        if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\Valve\\Steam", L"SteamPath", RRF_RT_REG_SZ, nullptr, path, &size)
            != ERROR_SUCCESS)
            return;
        std::ifstream file(fs::path(path) / "config" / "loginusers.vdf");
        if (!file)
            return;
        std::stringstream text;
        text << file.rdbuf();
        const std::string content = text.str();
        for (std::size_t i = 0; i + 17 <= content.size(); ++i)
        {
            if (content.compare(i, 7, "7656119") != 0 || (i > 0 && isdigit(static_cast<unsigned char>(content[i - 1]))))
                continue;
            std::size_t end = i;
            while (end < content.size() && isdigit(static_cast<unsigned char>(content[end])))
                ++end;
            if (end - i == 17)
                out.insert(AccountId(std::stoull(content.substr(i, 17))));
            i = end;
        }
    }

    // The game's fullscreen window covers any dialog from inside the game (tested 2026-11-30), so the game is closed at
    // once, before it reads a save, and the explanation opens in Notepad from a text file next to steam_config.ini.
    [[noreturn]] void Refuse(std::uint64_t steamId)
    {
        const std::string text =
            "BreakersRevived stopped the game to protect your save.\r\n\r\n"
            "steam_config.ini uses SteamID " + std::to_string(steamId) + ", which is a real Steam account on this PC.\r\n"
            "With it, the game would open that account's official save and start character creation over it.\r\n\r\n"
            "Fix: put a made-up steamid in bin\\BreakersRevived\\steam_config.ini (for example 7656119990000xxxx),\r\n"
            "then start the game again. Your save was not touched.\r\n";
        Logger::Fatal("SaveGuard: steamid " + std::to_string(steamId) +
                      " is a real Steam account on this PC (Steam registry / loginusers.vdf); closing the game before "
                      "it reads a save");
        Logger::Flush();

        const fs::path note = fs::path(SteamConfig::GetPath()).parent_path() / "SAVE-PROTECTION-stopped-the-game.txt";
        {
            std::ofstream out(note, std::ios::binary | std::ios::trunc);
            out << text;
        }
        std::wstring command = L"notepad.exe \"" + note.wstring() + L"\"";
        STARTUPINFOW startup{};
        startup.cb = sizeof(startup);
        PROCESS_INFORMATION process{};
        if (CreateProcessW(nullptr, command.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &startup, &process))
        {
            CloseHandle(process.hThread);
            CloseHandle(process.hProcess);
        }
        TerminateProcess(GetCurrentProcess(), 3);
        for (;;)
            Sleep(1000);
    }

    fs::path SaveRoot()
    {
        wchar_t local[MAX_PATH];
        const DWORD n = GetEnvironmentVariableW(L"LOCALAPPDATA", local, MAX_PATH);
        if (n == 0 || n >= MAX_PATH)
            return {};
        return fs::path(local) / "BANDAI NAMCO Entertainment" / "DRAGON BALL THE BREAKERS" / "Saved" / "SaveGames";
    }

    std::string Stamp()
    {
        SYSTEMTIME t;
        GetLocalTime(&t);
        char buffer[32];
        std::snprintf(buffer, sizeof(buffer), "%04u%02u%02u-%02u%02u%02u", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute,
                      t.wSecond);
        return buffer;
    }

    void Backup()
    {
        const std::string ini = SteamConfig::GetPath();
        if (GetPrivateProfileIntA("steam", "save_backup", 1, ini.c_str()) == 0)
        {
            Logger::Info("SaveGuard: save backup off (save_backup=0)");
            return;
        }
        const int keep = std::max(1, static_cast<int>(GetPrivateProfileIntA("steam", "save_backup_keep", 10, ini.c_str())));

        const fs::path root = SaveRoot();
        std::error_code ec;
        if (root.empty() || !fs::is_directory(root, ec))
        {
            Logger::Info("SaveGuard: no SaveGames folder yet, nothing to back up");
            return;
        }

        const fs::path backups = root.parent_path() / "BreakersRevived-save-backups";
        const fs::path target = backups / Stamp();
        fs::create_directories(target, ec);
        fs::copy(root, target, fs::copy_options::recursive | fs::copy_options::overwrite_existing, ec);
        if (ec)
        {
            Logger::Error("SaveGuard: save backup to " + target.string() + " failed: " + ec.message());
            return;
        }
        std::uintmax_t bytes = 0;
        for (auto it = fs::recursive_directory_iterator(target, ec); !ec && it != fs::recursive_directory_iterator(); it.increment(ec))
            if (it->is_regular_file(ec))
                bytes += it->file_size(ec);
        Logger::Info("SaveGuard: saves backed up to " + target.string() + " (" + std::to_string(bytes) + " bytes)");

        // Keep the newest `keep` copies (names are timestamps, so name order is time order).
        std::vector<fs::path> copies;
        for (const auto& entry : fs::directory_iterator(backups, ec))
            if (entry.is_directory(ec))
                copies.push_back(entry.path());
        std::sort(copies.begin(), copies.end());
        for (std::size_t i = 0; i + keep < copies.size(); ++i)
        {
            fs::remove_all(copies[i], ec);
            Logger::Info("SaveGuard: removed old save backup " + copies[i].filename().string());
        }
    }
}

void SaveGuard::Run(std::uint64_t steamId)
{
    std::set<std::uint32_t> known;
    ReadRegistryAccounts(known);
    ReadLoginUsers(known);
    if (known.count(AccountId(steamId)) != 0)
        Refuse(steamId);
    Logger::Info("SaveGuard: steamid " + std::to_string(steamId) + " is not one of the " + std::to_string(known.size()) +
                 " Steam account(s) known on this PC");

    Backup();
}
