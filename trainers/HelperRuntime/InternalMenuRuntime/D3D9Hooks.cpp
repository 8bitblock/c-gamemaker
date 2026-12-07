#include "D3D9Menu.h"
#include "MenuPresent.h"
#include <wrl/client.h>
#include <MinHook.h>
#include <array>
#include <utility>

using Microsoft::WRL::ComPtr;
namespace {
SRWLOCK hookLock = SRWLOCK_INIT;
thread_local bool presenting{};
constexpr size_t MaxTables = 8;
struct Entry {
    void* target{};
    void* original{};
    using Prologue = std::array<BYTE, 10>;
    Prologue plain{}, installed{};
    bool enabled{};
    bool Snapshot(Prologue& bytes) const noexcept {
        SIZE_T read{};
        return ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<const BYTE*>(target) - 5,
            bytes.data(), bytes.size(), &read) && read == bytes.size();
    }
};
using Entries = std::array<Entry, MaxTables>;
Entries devices{}, extended{}, swaps{};
using Present = HRESULT(STDMETHODCALLTYPE*)(IDirect3DDevice9*, const RECT*, const RECT*, HWND, const RGNDATA*);
using PresentEx = HRESULT(STDMETHODCALLTYPE*)(IDirect3DDevice9Ex*, const RECT*, const RECT*, HWND, const RGNDATA*, DWORD);
using Swap = HRESULT(STDMETHODCALLTYPE*)(IDirect3DSwapChain9*, const RECT*, const RECT*, HWND, const RGNDATA*, DWORD);

template<typename Next>
HRESULT PresentFrame(IDirect3DSwapChain9* swap, const RECT* source, const RECT* destination,
    HWND window, const RGNDATA* dirty, DWORD flags, Next next) noexcept {
    if (presenting) return next();
    presenting = true;
    MenuSubmission submission{};
    // Partial/redirected presentations do not promise a complete game-client
    // back buffer. Nonblocking Presents can fail and retry that same buffer,
    // which would repeatedly blend translucent pixels. Use fallback for both.
    if (swap && !source && !destination && !dirty && !(flags & (D3DPRESENT_DONOTFLIP | D3DPRESENT_DONOTWAIT)))
        submission = DrawMenuBeforeD3D9Present(swap, window);
    const HRESULT result = next();
    ConfirmMenuPresent(submission, result);
    presenting = false;
    return result;
}
template<size_t I>
HRESULT STDMETHODCALLTYPE OnPresent(IDirect3DDevice9* device, const RECT* source, const RECT* destination,
    HWND window, const RGNDATA* dirty) {
    const auto next = reinterpret_cast<Present>(InterlockedCompareExchangePointer(&devices[I].original, nullptr, nullptr));
    ComPtr<IDirect3DSwapChain9> swap;
    if (!presenting) device->GetSwapChain(0, &swap);
    return PresentFrame(swap.Get(), source, destination, window, dirty, 0,
        [&] { return next(device, source, destination, window, dirty); });
}
template<size_t I>
HRESULT STDMETHODCALLTYPE OnPresentEx(IDirect3DDevice9Ex* device, const RECT* source, const RECT* destination,
    HWND window, const RGNDATA* dirty, DWORD flags) {
    const auto next = reinterpret_cast<PresentEx>(InterlockedCompareExchangePointer(&extended[I].original, nullptr, nullptr));
    ComPtr<IDirect3DSwapChain9> swap;
    if (!presenting) device->GetSwapChain(0, &swap);
    return PresentFrame(swap.Get(), source, destination, window, dirty, flags,
        [&] { return next(device, source, destination, window, dirty, flags); });
}
template<size_t I>
HRESULT STDMETHODCALLTYPE OnSwap(IDirect3DSwapChain9* swap, const RECT* source, const RECT* destination,
    HWND window, const RGNDATA* dirty, DWORD flags) {
    const auto next = reinterpret_cast<Swap>(InterlockedCompareExchangePointer(&swaps[I].original, nullptr, nullptr));
    return PresentFrame(swap, source, destination, window, dirty, flags,
        [&] { return next(swap, source, destination, window, dirty, flags); });
}
template<size_t... I> std::array<void*, MaxTables> DeviceHooks(std::index_sequence<I...>) { return {reinterpret_cast<void*>(&OnPresent<I>)...}; }
template<size_t... I> std::array<void*, MaxTables> ExtendedHooks(std::index_sequence<I...>) { return {reinterpret_cast<void*>(&OnPresentEx<I>)...}; }
template<size_t... I> std::array<void*, MaxTables> SwapHooks(std::index_sequence<I...>) { return {reinterpret_cast<void*>(&OnSwap<I>)...}; }
const auto deviceHooks = DeviceHooks(std::make_index_sequence<MaxTables>{});
const auto extendedHooks = ExtendedHooks(std::make_index_sequence<MaxTables>{});
const auto swapHooks = SwapHooks(std::make_index_sequence<MaxTables>{});

bool SystemEntry(void* target) noexcept {
    MEMORY_BASIC_INFORMATION info{};
    return target && VirtualQuery(target, &info, sizeof(info)) == sizeof(info) && info.State == MEM_COMMIT &&
        info.Type == MEM_IMAGE && info.AllocationBase == GetModuleHandleW(L"d3d9.dll") &&
        (info.Protect == PAGE_EXECUTE_READ || info.Protect == PAGE_EXECUTE_WRITECOPY || info.Protect == PAGE_EXECUTE_READWRITE);
}
bool Install(Entries& entries, const std::array<void*, MaxTables>& hooks, void** slot) noexcept {
    // D3D9 creates per-device copies of its vtable. Hook the known runtime's
    // executable method, never retain the probe's soon-to-be-freed table.
    const auto target = *slot;
    if (!SystemEntry(target)) return false;
    for (size_t i = 0; i < entries.size(); ++i) {
        auto& entry = entries[i];
        if (entry.target && entry.target != target) continue;
        if (entry.enabled) return true;
        entry.target = target;
        if (!entry.original && (!entry.Snapshot(entry.plain) || MH_CreateHook(target, hooks[i], &entry.original) != MH_OK)) return false;
        Entry::Prologue bytes{};
        if (!entry.Snapshot(bytes) || bytes != entry.plain || MH_EnableHook(target) != MH_OK) return false;
        entry.enabled = true;
        entry.Snapshot(entry.installed);
        return true;
    }
    return false;
}
bool InstallDevice(IDirect3DDevice9* device) noexcept {
    auto table = *reinterpret_cast<void***>(device);
    bool installed = Install(devices, deviceHooks, table + 17); // IDirect3DDevice9::Present.
    ComPtr<IDirect3DDevice9Ex> newer;
    if (SUCCEEDED(device->QueryInterface(IID_PPV_ARGS(&newer)))) {
        auto extendedTable = *reinterpret_cast<void***>(newer.Get());
        installed |= Install(devices, deviceHooks, extendedTable + 17);
        installed |= Install(extended, extendedHooks, extendedTable + 121); // PresentEx.
    }
    ComPtr<IDirect3DSwapChain9> swap;
    if (SUCCEEDED(device->GetSwapChain(0, &swap)))
        installed |= Install(swaps, swapHooks, *reinterpret_cast<void***>(swap.Get()) + 3);
    return installed;
}
}

bool InstallD3D9MenuHooks() noexcept {
    // Do not load another graphics API just because Auto is selected.
    HMODULE module = GetModuleHandleW(L"d3d9.dll");
    if (!module) return false;
    HMODULE retained{};
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN, L"d3d9.dll", &retained)) return false;
    const auto initialized = MH_Initialize();
    if (initialized != MH_OK && initialized != MH_ERROR_ALREADY_INITIALIZED) return false;
    HWND window = CreateWindowExW(0, L"STATIC", nullptr, WS_POPUP, 0, 0, 8, 8, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (!window) return false;
    D3DPRESENT_PARAMETERS desc{};
    desc.BackBufferWidth = desc.BackBufferHeight = 8; desc.BackBufferFormat = D3DFMT_UNKNOWN;
    desc.BackBufferCount = 1; desc.SwapEffect = D3DSWAPEFFECT_DISCARD; desc.hDeviceWindow = window;
    desc.Windowed = TRUE; desc.PresentationInterval = D3DPRESENT_INTERVAL_IMMEDIATE;
    bool installed = false;
    using Create = IDirect3D9*(WINAPI*)(UINT);
    using CreateEx = HRESULT(WINAPI*)(UINT, IDirect3D9Ex**);
    const auto create = reinterpret_cast<Create>(reinterpret_cast<void*>(GetProcAddress(module, "Direct3DCreate9")));
    const auto createEx = reinterpret_cast<CreateEx>(reinterpret_cast<void*>(GetProcAddress(module, "Direct3DCreate9Ex")));
    ComPtr<IDirect3D9> factory;
    if (create) factory.Attach(create(D3D_SDK_VERSION));
    ComPtr<IDirect3D9Ex> factoryEx;
    if (createEx) createEx(D3D_SDK_VERSION, &factoryEx);
    for (UINT adapter = 0; factory && adapter < factory->GetAdapterCount(); ++adapter) {
        ComPtr<IDirect3DDevice9> device;
        if (SUCCEEDED(factory->CreateDevice(adapter, D3DDEVTYPE_HAL, window,
                D3DCREATE_SOFTWARE_VERTEXPROCESSING | D3DCREATE_NOWINDOWCHANGES, &desc, &device))) {
            AcquireSRWLockExclusive(&hookLock);
            installed |= InstallDevice(device.Get());
            ReleaseSRWLockExclusive(&hookLock);
        }
        ComPtr<IDirect3DDevice9Ex> extendedDevice;
        if (factoryEx && SUCCEEDED(factoryEx->CreateDeviceEx(adapter, D3DDEVTYPE_HAL, window,
                D3DCREATE_SOFTWARE_VERTEXPROCESSING | D3DCREATE_NOWINDOWCHANGES, &desc, nullptr, &extendedDevice))) {
            AcquireSRWLockExclusive(&hookLock);
            installed |= InstallDevice(extendedDevice.Get());
            ReleaseSRWLockExclusive(&hookLock);
        }
    }
    DestroyWindow(window);
    return installed;
}

void DeactivateD3D9MenuHooks() noexcept {
    AcquireSRWLockExclusive(&hookLock);
    const auto restore = [](Entries& entries) {
        for (auto& entry : entries) {
            Entry::Prologue bytes{};
            if (entry.enabled && entry.Snapshot(bytes) && bytes == entry.installed && MH_DisableHook(entry.target) == MH_OK)
                entry.enabled = false;
        }
    };
    restore(devices); restore(extended); restore(swaps);
    // Trampolines and downstream callbacks stay alive for in-flight Presents.
    ReleaseSRWLockExclusive(&hookLock);
}
