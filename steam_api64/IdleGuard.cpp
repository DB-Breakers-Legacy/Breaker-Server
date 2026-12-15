#include "StdInc.h"

#include "IdleGuard.h"

#include "HookManager.h"
#include "Logger.h"

namespace
{
    // sub_140661900 is the 120s idle timer in a match, holding a pad button doesnt count as input for it
    constexpr std::uintptr_t kIdleCheckRva = 0x661900;
    // sub_140174A90 runs every frame while a character is in StateInteract (time machine, revives etc)
    constexpr std::uintptr_t kInteractActionRva = 0x174A90;
    constexpr std::uintptr_t kStateInteractVftableRva = 0x118FF38;
    constexpr std::uintptr_t kCharacterTableRva = 0x33B9600;
    constexpr std::uint32_t kCharacterTableSize = 0x2000;
    constexpr std::uintptr_t kGameGlobalPtrRva = 0x177E470;
    constexpr std::uintptr_t kLocalPlayerSlot = 0x66B8;
    constexpr std::uintptr_t kCharSlot = 0x1F4;
    constexpr std::uintptr_t kIdleTimerRunning = 0x368;
    constexpr ULONGLONG kInteractGraceMs = 1000;

    using IdleCheckFn = void(__fastcall*)(std::uintptr_t);
    using InteractActionFn = std::uint64_t(__fastcall*)(std::uintptr_t);

    std::uintptr_t g_Base = 0;
    IdleCheckFn g_OriginalIdleCheck = nullptr;
    InteractActionFn g_OriginalInteractAction = nullptr;
    ULONGLONG g_LastInteract = 0;

    template <typename T>
    T& At(std::uintptr_t address)
    {
        return *reinterpret_cast<T*>(address);
    }

    bool IsLocalPlayer(std::uint32_t handle)
    {
        if (handle == 0 || handle >= kCharacterTableSize)
            return false;
        const std::uintptr_t character = At<std::uintptr_t>(g_Base + kCharacterTableRva + handle * 16);
        const std::uintptr_t game = At<std::uintptr_t>(g_Base + kGameGlobalPtrRva);
        return character != 0 && game != 0 && At<std::uint32_t>(character + kCharSlot) == At<std::uint32_t>(game + kLocalPlayerSlot);
    }

    std::uint64_t __fastcall InteractActionDetour(std::uintptr_t action)
    {
        const std::uintptr_t state = action != 0 ? At<std::uintptr_t>(action) : 0;
        if (state != 0 && At<std::uintptr_t>(state) == g_Base + kStateInteractVftableRva && IsLocalPlayer(At<std::uint32_t>(state + 8)))
            g_LastInteract = GetTickCount64();
        return g_OriginalInteractAction(action);
    }

    void __fastcall IdleCheckDetour(std::uintptr_t self)
    {
        if (g_LastInteract != 0 && GetTickCount64() - g_LastInteract < kInteractGraceMs)
            At<std::uint8_t>(self + kIdleTimerRunning) = 0;
        g_OriginalIdleCheck(self);
    }

    bool Hook(std::uintptr_t rva, void* detour, void** original, const char* name)
    {
        void* target = reinterpret_cast<void*>(g_Base + rva);
        if (!HookManager::Create(target, detour, original) || !HookManager::Enable(target))
        {
            Logger::Error(std::string("IdleGuard: failed to hook ") + name);
            return false;
        }
        return true;
    }
}

bool IdleGuard::Init()
{
    g_Base = reinterpret_cast<std::uintptr_t>(GetModuleHandleW(nullptr));
    if (g_Base == 0)
        return false;
    if (!Hook(kInteractActionRva, reinterpret_cast<void*>(&InteractActionDetour),
            reinterpret_cast<void**>(&g_OriginalInteractAction), "sub_140174A90 (StateInteract action)"))
        return false;
    if (!Hook(kIdleCheckRva, reinterpret_cast<void*>(&IdleCheckDetour),
            reinterpret_cast<void**>(&g_OriginalIdleCheck), "sub_140661900 (match idle timer)"))
        return false;
    Logger::Info("IdleGuard: holding an interaction resets the match idle timer");
    return true;
}
