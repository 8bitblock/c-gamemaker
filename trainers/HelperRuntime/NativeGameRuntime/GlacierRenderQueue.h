#pragma once

// Both the gameplay helper and the internal renderer use the same verified WOA
// 3.290.1.0 layout. The caller checks the full executable identity first.
namespace GlacierPresentation {
inline uintptr_t Pointer(uintptr_t base, size_t offset = 0) noexcept {
    if (base < 0x10000 || base > 0x00007FFFFFFFFFFFULL - offset - sizeof(uintptr_t)) return 0;
    uintptr_t value{};
    SIZE_T copied{};
    return ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(base + offset), &value, sizeof(value), &copied)
        && copied == sizeof(value) ? value : 0;
}

inline uintptr_t DeviceSlot(uintptr_t image) noexcept {
    const auto Anchor = [image](size_t rva, const char* hex) {
        BYTE actual[64]{};
        const size_t length = strlen(hex) / 2;
        SIZE_T copied{};
        if (length > sizeof(actual) || !ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(image + rva),
                actual, length, &copied) || copied != length) return false;
        constexpr char digits[] = "0123456789ABCDEF";
        for (size_t i = 0; i < length; ++i)
            if (digits[actual[i] >> 4] != hex[i * 2] || digits[actual[i] & 15] != hex[i * 2 + 1]) return false;
        return true;
    };
    if (!Anchor(0x1243A58, "498B4F084C8D4D67488B15B174F1014C8D45E74C896567488B01488B9248A80F03FF5050") ||
        !Anchor(0x1243A8C, "488B4D674D8D4710488D15ED57D100488B01FF10") ||
        !Anchor(0x1192C4D, "488BD6488BC8E8F8F60A00EB03498BC7488983A80A0100")) return 0;
    return image + 0x315AF18;
}

struct Snapshot { uintptr_t device{}, wrapper{}, chain{}, factory{}, queue{}; };
inline Snapshot ReadPresentation(uintptr_t slot, uintptr_t presentingChain = 0) noexcept {
    auto device = Pointer(slot);
    auto wrapper = Pointer(device, 0x10AA8);
    auto chain = Pointer(wrapper, 0x10);
    if (!chain || (presentingChain && chain != presentingChain)) return {};
    return {device, wrapper, chain, Pointer(wrapper, 8), Pointer(device, 0x30FA848)};
}

inline bool RuntimeVtable(uintptr_t table, HMODULE first, HMODULE second = nullptr) noexcept {
    MEMORY_BASIC_INFORMATION info{};
    return table && VirtualQuery(reinterpret_cast<void*>(table), &info, sizeof(info)) == sizeof(info) &&
        info.Type == MEM_IMAGE && info.State == MEM_COMMIT &&
        ((first && info.AllocationBase == first) || (second && info.AllocationBase == second));
}

inline IUnknown* RetainQueue(uintptr_t address) noexcept {
    __try {
        auto queue = reinterpret_cast<IUnknown*>(address);
        queue->AddRef();
        return queue;
    }
    __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH)
    { return nullptr; }
}

// Retain the queue only while executing Present on the exact live chain. Do
// not call a COM method on a swap-chain pointer sampled on the watchdog thread.
inline IUnknown* QueueForPresent(uintptr_t slot, void* chain) noexcept {
    if (!slot || !chain) return nullptr;
    const auto first = ReadPresentation(slot, reinterpret_cast<uintptr_t>(chain));
    if (!RuntimeVtable(Pointer(first.factory), GetModuleHandleW(L"dxgi.dll")) ||
        !RuntimeVtable(Pointer(first.queue), GetModuleHandleW(L"D3D12Core.dll"), GetModuleHandleW(L"d3d12.dll"))) return nullptr;
    auto retained = RetainQueue(first.queue);
    if (!retained) return nullptr;
    const auto again = ReadPresentation(slot, reinterpret_cast<uintptr_t>(chain));
    if (first.device == again.device && first.wrapper == again.wrapper && first.factory == again.factory && first.queue == again.queue) return retained;
    retained->Release();
    return nullptr;
}
}
