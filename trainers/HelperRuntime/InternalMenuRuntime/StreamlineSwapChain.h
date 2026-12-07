#pragma once
#include <dxgi1_2.h>
#include <wrl/client.h>

namespace StreamlinePresentation {
// NVIDIA's documented overlay interface: ProgrammingGuide.md, section 5.3.
// Query it only during a genuine Present, while the caller owns the proxy.
constexpr GUID NativeInterface = {0xadec44e2, 0x61f0, 0x45c3, {0xad,0x9f,0x1b,0x37,0x37,0x92,0x84,0xff}};

inline bool ImageAddress(const void* address, HMODULE module) noexcept {
    MEMORY_BASIC_INFORMATION info{};
    return address && module && VirtualQuery(address, &info, sizeof(info)) == sizeof(info) &&
        info.State == MEM_COMMIT && info.Type == MEM_IMAGE && info.AllocationBase == module &&
        (info.Protect == PAGE_READONLY || info.Protect == PAGE_WRITECOPY || info.Protect == PAGE_READWRITE);
}
inline HMODULE Module() noexcept {
    const auto module = GetModuleHandleW(L"sl.interposer.dll");
    return module && GetProcAddress(module, "slGetNativeInterface") ? module : nullptr;
}
inline bool PresentTable(void** table) noexcept {
    const auto dxgi = GetModuleHandleW(L"dxgi.dll"), streamline = Module();
    return (ImageAddress(table, dxgi) && ImageAddress(table + 22, dxgi)) ||
        (ImageAddress(table, streamline) && ImageAddress(table + 22, streamline));
}
inline bool Resolve(IDXGISwapChain* presenting, Microsoft::WRL::ComPtr<IDXGISwapChain>& native) noexcept {
    native.Reset();
    if (!presenting) return false;
    auto table = *reinterpret_cast<void***>(presenting);
    const auto dxgi = GetModuleHandleW(L"dxgi.dll");
    if (ImageAddress(table, dxgi)) { native = presenting; return true; }
    if (!ImageAddress(table, Module())) return false;
    Microsoft::WRL::ComPtr<IUnknown> base;
    if (FAILED(presenting->QueryInterface(NativeInterface, &base)) || !base || FAILED(base.As(&native))) return false;
    if (!ImageAddress(*reinterpret_cast<void***>(native.Get()), dxgi)) { native.Reset(); return false; }
    return true;
}
}
