#include "SessionTrace.h"

#include "HookManager.h"
#include "Logger.h"
#include "SteamConfig.h"

#include <Windows.h>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>

// See SessionTrace.h. RVAs are for Ver.1.9.1.002 (image base 0x140000000); each was read with rea in breakers-re:
//   0x54c860  CSessionDiarkis slot 12: if running && present == expected && !done -> send 127 RoomStartP2PSync
//   0xd8d800  Diarkis room PUSH dispatcher (version 1 only)
//   0xd8def0  Diarkis room RESPONSE dispatcher
//   0xd96d70  raise "member message" (room message push item)
//   accessors on a Diarkis command event: 0xd57980 version (char), 0xd57970 command (u16), 0xd579b0 status (u8),
//   0xce6170 payload (std::vector<u8>*); 0xce95e0 payload of a payload event.
// SEH (__try) is kept in helpers that touch only plain values; strings are built outside them.
namespace
{
    std::uintptr_t g_Base = 0;

    using SessionCheckFn = void(__fastcall*)(void* session);
    using DispatchFn = void(__fastcall*)(void* room, void* event);
    using CharGetter = char(__fastcall*)(void* event);
    using U16Getter = unsigned short(__fastcall*)(void* event);
    using U8Getter = unsigned char(__fastcall*)(void* event);
    using BytesGetter = std::uintptr_t*(__fastcall*)(void* event);   // -> {begin, end, cap}
    using VirtBool = char(__fastcall*)(void* self);
    using VirtInt = int(__fastcall*)(void* self);

    SessionCheckFn g_SessionCheckOrig = nullptr;
    DispatchFn g_PushOrig = nullptr;
    DispatchFn g_ResponseOrig = nullptr;
    DispatchFn g_MemberMessageOrig = nullptr;
    // 0x546ed0: CSessionDiarkis member number = stoull(user id), 0 when the id has a non-digit. Arg: {const char*, size}.
    using IdHashFn = unsigned long long(__fastcall*)(const std::uintptr_t* text);
    IdHashFn g_IdHashOrig = nullptr;
    int g_IdHashLogged = 0;

    struct SessionState { int running, present, expected, done, flag176, flag232; };
    struct CommandInfo { int version, command, status; std::size_t size; unsigned char head[64]; };

    std::uintptr_t Rva(std::uintptr_t rva) { return g_Base + rva; }

    bool CopyPayload(const std::uintptr_t* vec, CommandInfo* out)
    {
        out->size = 0;
        if (vec == nullptr || vec[0] == 0 || vec[1] < vec[0])
            return false;
        out->size = static_cast<std::size_t>(vec[1] - vec[0]);
        std::memcpy(out->head, reinterpret_cast<const void*>(vec[0]), out->size < sizeof(out->head) ? out->size : sizeof(out->head));
        return true;
    }

    bool ReadSession(void* session, SessionState* s)
    {
        __try
        {
            auto** vt = *reinterpret_cast<void***>(session);
            s->running = reinterpret_cast<VirtBool>(vt[0x70 / 8])(session);
            s->present = reinterpret_cast<VirtInt>(vt[0xa0 / 8])(session);
            s->expected = reinterpret_cast<VirtInt>(vt[0xa8 / 8])(session);
            s->done = reinterpret_cast<VirtBool>(vt[0x80 / 8])(session);
            s->flag176 = reinterpret_cast<const unsigned char*>(session)[176];
            s->flag232 = reinterpret_cast<const unsigned char*>(session)[232];
            return true;
        }
        __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
    }

    bool ReadCommand(void* event, CommandInfo* c)
    {
        __try
        {
            c->version = reinterpret_cast<CharGetter>(Rva(0xd57980))(event);
            c->command = reinterpret_cast<U16Getter>(Rva(0xd57970))(event);
            c->status = reinterpret_cast<U8Getter>(Rva(0xd579b0))(event);
            CopyPayload(reinterpret_cast<BytesGetter>(Rva(0xce6170))(event), c);
            return true;
        }
        __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
    }

    bool ReadPayloadEvent(void* args, CommandInfo* c)
    {
        __try
        {
            c->version = c->command = c->status = 0;
            CopyPayload(reinterpret_cast<BytesGetter>(Rva(0xce95e0))(args), c);
            return true;
        }
        __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
    }

    std::string Hex(const CommandInfo& c)
    {
        std::string out = std::to_string(c.size) + " bytes ";
        char byte[4];
        for (std::size_t i = 0; i < c.size && i < sizeof(c.head); ++i)
        {
            std::snprintf(byte, sizeof(byte), "%02X", c.head[i]);
            out += byte;
        }
        if (c.size > sizeof(c.head))
            out += "...";
        return out;
    }

    void __fastcall SessionCheckDetour(void* session)
    {
        SessionState s{};
        if (ReadSession(session, &s))
        {
            static std::string last;
            char line[200];
            std::snprintf(line, sizeof(line),
                          "SessionTrace: CSessionDiarkis 127-check running=%d present=%d expected=%d done=%d +176=%d +232=%d",
                          s.running, s.present, s.expected, s.done, s.flag176, s.flag232);
            if (last != line)
            {
                last = line;
                Logger::Info(line);
            }
        }
        else
        {
            static bool failedOnce = false;
            if (!failedOnce)
            {
                failedOnce = true;
                Logger::Info("SessionTrace: CSessionDiarkis 127-check: read failed");
            }
        }
        g_SessionCheckOrig(session);
    }

    void LogCommand(const char* what, void* event)
    {
        CommandInfo c{};
        if (ReadCommand(event, &c))
            Logger::Info(std::string("SessionTrace: room ") + what + " v" + std::to_string(c.version) + " cmd=" +
                         std::to_string(c.command) + " status=" + std::to_string(c.status) + " payload " + Hex(c));
        else
            Logger::Info(std::string("SessionTrace: room ") + what + ": read failed");
    }

    void __fastcall PushDetour(void* room, void* event)
    {
        LogCommand("push", event);
        g_PushOrig(room, event);
    }

    void __fastcall ResponseDetour(void* room, void* event)
    {
        LogCommand("response", event);
        g_ResponseOrig(room, event);
    }

    void __fastcall MemberMessageDetour(void* room, void* args)
    {
        CommandInfo c{};
        if (ReadPayloadEvent(args, &c))
            Logger::Info("SessionTrace: member message raised, payload " + Hex(c));
        else
            Logger::Info("SessionTrace: member message raised: read failed");
        g_MemberMessageOrig(room, args);
    }

    bool CopyIdText(const std::uintptr_t* text, char* out, std::size_t cap)
    {
        __try
        {
            const std::size_t size = static_cast<std::size_t>(text[1]);
            const std::size_t n = size < cap - 1 ? size : cap - 1;
            std::memcpy(out, reinterpret_cast<const void*>(text[0]), n);
            out[n] = 0;
            return true;
        }
        __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
    }

    unsigned long long __fastcall IdHashDetour(const std::uintptr_t* text)
    {
        const unsigned long long result = g_IdHashOrig(text);
        if (g_IdHashLogged < 40)
        {
            ++g_IdHashLogged;
            char id[48] = "?";
            CopyIdText(text, id, sizeof(id));
            Logger::Info(std::string("SessionTrace: member number of '") + id + "' = " + std::to_string(result));
        }
        return result;
    }

    bool HookOne(std::uintptr_t rva, void* detour, void** original, const char* name)
    {
        void* target = reinterpret_cast<void*>(g_Base + rva);
        if (!HookManager::Create(target, detour, original) || !HookManager::Enable(target))
        {
            Logger::Error(std::string("SessionTrace: failed to hook ") + name);
            return false;
        }
        Logger::Info(std::string("SessionTrace: hooked ") + name);
        return true;
    }
}

bool SessionTrace::Init()
{
    if (GetPrivateProfileIntA("steam", "session_trace", 0, SteamConfig::GetPath().c_str()) == 0)
        return true;
    g_Base = reinterpret_cast<std::uintptr_t>(GetModuleHandleW(nullptr));
    if (g_Base == 0)
        return false;
    Logger::Info("SessionTrace: on (session_trace=1), log-only hooks for the E0 P2P session trace");
    HookOne(0x54c860, reinterpret_cast<void*>(&SessionCheckDetour), reinterpret_cast<void**>(&g_SessionCheckOrig), "CSessionDiarkis 127-check");
    HookOne(0xd8d800, reinterpret_cast<void*>(&PushDetour), reinterpret_cast<void**>(&g_PushOrig), "room push dispatcher");
    HookOne(0xd8def0, reinterpret_cast<void*>(&ResponseDetour), reinterpret_cast<void**>(&g_ResponseOrig), "room response dispatcher");
    HookOne(0x546ed0, reinterpret_cast<void*>(&IdHashDetour), reinterpret_cast<void**>(&g_IdHashOrig), "member number (stoull of user id)");
    HookOne(0xd96d70, reinterpret_cast<void*>(&MemberMessageDetour), reinterpret_cast<void**>(&g_MemberMessageOrig), "member message raise");
    return true;
}
