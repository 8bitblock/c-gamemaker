#include "OpenGLMenu.h"
#include "MenuHooks.h"
#include "MenuPresent.h"
#include <MinHook.h>
#include <array>

namespace {
using Swap = BOOL(WINAPI*)(HDC);
using SwapLayers = BOOL(WINAPI*)(HDC, UINT);
thread_local bool insideSwap{};

// GDI and WGL entry points can call one another. Submit and acknowledge only the
// outermost successful swap of the main plane; pass every original call through.
template<typename Present>
BOOL PresentMain(HDC dc, bool mainPlane, Present present) noexcept {
    if (insideSwap || !mainPlane) return present();
    insideSwap = true;
    const DWORD before = GetLastError();
    const auto submission = DrawMenuBeforeSwap(dc);
    SetLastError(before);
    const BOOL ok = present();
    const DWORD after = GetLastError();
    ConfirmMenuPresent(submission, ok ? S_OK : E_FAIL);
    insideSwap = false;
    SetLastError(after);
    return ok;
}

struct Hook {
    const wchar_t* module;
    const char* name;
    void* detour;
    void* entry{};
    void* original{};
    // A MinHook x64 patch can start at the entry or in its 5-byte hotpatch
    // space. Preserve a later overlay's jump when disabling or re-enabling.
    using Prologue = std::array<BYTE, 10>;
    Prologue plain{}, installed{};
    bool enabled{};

    bool Snapshot(Prologue& out) const noexcept {
        SIZE_T copied{};
        const auto start = reinterpret_cast<const BYTE*>(reinterpret_cast<UINT_PTR>(entry) - 5);
        return ReadProcessMemory(GetCurrentProcess(), start, out.data(), out.size(), &copied) && copied == out.size();
    }
    bool Enable() noexcept {
        if (enabled) return true;
        if (!original) {
            HMODULE owner{};
            if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN, module, &owner)) return false;
            entry = reinterpret_cast<void*>(GetProcAddress(owner, name));
            if (!entry || !Snapshot(plain) || MH_CreateHook(entry, detour, &original) != MH_OK) return false;
        }
        Prologue bytes{};
        if (!Snapshot(bytes) || bytes != plain || MH_EnableHook(entry) != MH_OK) return false;
        enabled = true;
        Snapshot(installed);
        return true;
    }
    void Disable() noexcept {
        Prologue bytes{};
        if (enabled && Snapshot(bytes) && bytes == installed && MH_DisableHook(entry) == MH_OK) enabled = false;
        // Keep pinned trampolines valid for swaps already on another thread.
    }
};
BOOL WINAPI OnGdiSwap(HDC);
BOOL WINAPI OnWglSwap(HDC);
BOOL WINAPI OnSwapLayers(HDC, UINT);
Hook hooks[]{
    {L"gdi32.dll", "SwapBuffers", reinterpret_cast<void*>(&OnGdiSwap)},
    {L"opengl32.dll", "wglSwapBuffers", reinterpret_cast<void*>(&OnWglSwap)},
    {L"opengl32.dll", "wglSwapLayerBuffers", reinterpret_cast<void*>(&OnSwapLayers)}
};
BOOL WINAPI OnGdiSwap(HDC dc) {
    return PresentMain(dc, true, [&] { return reinterpret_cast<Swap>(hooks[0].original)(dc); });
}
BOOL WINAPI OnWglSwap(HDC dc) {
    return PresentMain(dc, true, [&] { return reinterpret_cast<Swap>(hooks[1].original)(dc); });
}
BOOL WINAPI OnSwapLayers(HDC dc, UINT flags) {
    return PresentMain(dc, (flags & WGL_SWAP_MAIN_PLANE) != 0, [&] { return reinterpret_cast<SwapLayers>(hooks[2].original)(dc, flags); });
}

bool HasSwapFormat(HWND window) noexcept {
    HDC dc = GetDC(window);
    if (!dc) return false;
    const bool supported = SupportedOpenGLFormat(dc, GetPixelFormat(dc), true);
    ReleaseDC(window, dc);
    return supported;
}
struct WindowSearch { HWND target; bool found{}; };
BOOL CALLBACK FindDrawable(HWND child, LPARAM data) {
    auto& search = *reinterpret_cast<WindowSearch*>(data);
    search.found = IsGameDrawable(search.target, child) && HasSwapFormat(child);
    return !search.found;
}
}

bool InstallOpenGLMenuHooks(HWND window) noexcept {
    if (!window || !GetModuleHandleW(L"opengl32.dll")) return false;
    WindowSearch search{window, HasSwapFormat(window)};
    if (!search.found) EnumChildWindows(window, FindDrawable, reinterpret_cast<LPARAM>(&search));
    return search.found && EnableOpenGLSwapHooks();
}

bool EnableOpenGLSwapHooks() noexcept {
    const auto initialized = MH_Initialize();
    if (initialized != MH_OK && initialized != MH_ERROR_ALREADY_INITIALIZED) return false;
    bool ready = false;
    for (auto& hook : hooks) ready |= hook.Enable();
    return ready;
}

void DeactivateOpenGLMenuHooks() noexcept {
    for (auto& hook : hooks) hook.Disable();
}
