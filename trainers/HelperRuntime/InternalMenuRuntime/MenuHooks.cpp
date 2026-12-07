#include "MenuHooks.h"
#include "MenuPresent.h"
#include "StreamlineSwapChain.h"
#include <wrl/client.h>
#include <array>
#include <utility>

namespace {
SRWLOCK pageLock = SRWLOCK_INIT;
SRWLOCK presentLock = SRWLOCK_INIT;
bool enabled{};
thread_local bool insidePresent{};

// Protect only process-lifetime image vtables belonging to DXGI. In particular,
// never record a private vtable that could be freed with the probe swap chain.
bool IsDxgiSlot(void** slot) noexcept {
    MEMORY_BASIC_INFORMATION info{};
    return VirtualQuery(slot, &info, sizeof(info)) == sizeof(info) && info.State == MEM_COMMIT &&
        info.Type == MEM_IMAGE && info.AllocationBase == GetModuleHandleW(L"dxgi.dll") &&
        (info.Protect == PAGE_READONLY || info.Protect == PAGE_WRITECOPY || info.Protect == PAGE_READWRITE);
}
bool IsPresentSlot(void** slot) noexcept {
    return IsDxgiSlot(slot) || StreamlinePresentation::ImageAddress(slot, StreamlinePresentation::Module());
}
bool PatchSlot(void** slot, void* replacement, void** original, bool present) noexcept;
bool ExchangeSlot(void** slot, void* expected, void* replacement) noexcept {
    DWORD previous{};
    if (!VirtualProtect(slot, sizeof(*slot), PAGE_READWRITE, &previous)) return false;
    const auto observed = InterlockedCompareExchangePointer(slot, replacement, expected);
    DWORD ignored{};
    VirtualProtect(slot, sizeof(*slot), previous, &ignored);
    return observed == expected;
}

// Distinct thunks keep the correct original even when the call was already
// in flight during detach, or another overlay has since replaced the vtable.
struct Entry { void** slot{}; void* original{}; };
constexpr size_t MaxTables = 12;
using Entries = std::array<Entry, MaxTables>;
Entries presents{}, presents1{};
using Present = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT);
using Present1 = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain1*, UINT, UINT, const DXGI_PRESENT_PARAMETERS*);

template<size_t Index>
HRESULT STDMETHODCALLTYPE OnPresent(IDXGISwapChain* chain, UINT interval, UINT flags) {
    auto next = reinterpret_cast<Present>(InterlockedCompareExchangePointer(&presents[Index].original, nullptr, nullptr));
    if (insidePresent) return next(chain, interval, flags);
    insidePresent = true;
    MenuSubmission draw{};
    if (!(flags & DXGI_PRESENT_TEST)) draw = DrawMenuBeforePresent(chain, true);
    const HRESULT result = next(chain, interval, flags);
    ConfirmMenuPresent(draw, result);
    insidePresent = false;
    return result;
}

template<size_t Index>
HRESULT STDMETHODCALLTYPE OnPresent1(IDXGISwapChain1* chain, UINT interval, UINT flags, const DXGI_PRESENT_PARAMETERS* parameters) {
    auto next = reinterpret_cast<Present1>(InterlockedCompareExchangePointer(&presents1[Index].original, nullptr, nullptr));
    if (insidePresent) return next(chain, interval, flags, parameters);
    insidePresent = true;
    MenuSubmission draw{};
    if (!(flags & DXGI_PRESENT_TEST)) {
        // Incremental Present1 only promises valid pixels for its dirty areas.
        // Drawing into or presenting untouched pixels breaks that contract.
        const bool fullFrame = parameters && !parameters->DirtyRectsCount && !parameters->pScrollRect && !parameters->pScrollOffset;
        draw = DrawMenuBeforePresent(chain, fullFrame);
    }
    const HRESULT result = next(chain, interval, flags, parameters);
    ConfirmMenuPresent(draw, result);
    insidePresent = false;
    return result;
}

template<size_t... I>
std::array<void*, MaxTables> BaseReplacements(std::index_sequence<I...>) {
    return {reinterpret_cast<void*>(&OnPresent<I>)...};
}
template<size_t... I>
std::array<void*, MaxTables> Replacements1(std::index_sequence<I...>) {
    return {reinterpret_cast<void*>(&OnPresent1<I>)...};
}
const auto baseHooks = BaseReplacements(std::make_index_sequence<MaxTables>{});
const auto hooks1 = Replacements1(std::make_index_sequence<MaxTables>{});

bool Install(Entries& entries, const std::array<void*, MaxTables>& replacements, void** slot) noexcept {
    for (size_t i = 0; i < entries.size(); ++i) {
        auto& entry = entries[i];
        if (entry.slot && entry.slot != slot) continue;
        entry.slot = slot;
        const bool installed = PatchSlot(slot, replacements[i], &entry.original, true);
        if (!installed && !entry.original) entry.slot = nullptr;
        return installed;
    }
    return false;
}
bool PatchSlot(void** slot, void* replacement, void** original, bool present) noexcept {
    if (!slot || !replacement || !original) return false;
    AcquireSRWLockExclusive(&pageLock);
    if (!(present ? IsPresentSlot(slot) : IsDxgiSlot(slot))) {
        ReleaseSRWLockExclusive(&pageLock);
        return false;
    }
    // Do not use an interlocked read on the read-only vtable page.
    void* current = *reinterpret_cast<void* volatile*>(slot);
    void* saved = InterlockedCompareExchangePointer(original, nullptr, nullptr);
    bool installed = saved && current == replacement;
    if (!installed && current && current != replacement && (!saved || saved == current)) {
        if (!IsDxgiSlot(slot)) {
            // Saved downstream callbacks outlive detach. Keep the known vendor's
            // image alive just as DXGI's process-lifetime tables remain alive.
            HMODULE retained{};
            if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                    reinterpret_cast<LPCWSTR>(slot), &retained)) {
                ReleaseSRWLockExclusive(&pageLock); return false;
            }
        }
        if (!saved) InterlockedExchangePointer(original, current);
        installed = ExchangeSlot(slot, current, replacement);
    }
    ReleaseSRWLockExclusive(&pageLock);
    return installed;
}
}

bool PatchMenuSlot(void** slot, void* replacement, void** original) noexcept {
    return PatchSlot(slot, replacement, original, false);
}

void RestoreMenuSlot(void** slot, void* replacement, void* original) noexcept {
    if (!slot || !replacement || !original) return;
    AcquireSRWLockExclusive(&pageLock);
    if (IsPresentSlot(slot) && *reinterpret_cast<void* volatile*>(slot) == replacement) ExchangeSlot(slot, replacement, original);
    ReleaseSRWLockExclusive(&pageLock);
}

void EnableMenuPresents(bool enable) noexcept {
    AcquireSRWLockExclusive(&presentLock);
    enabled = enable;
    if (!enable) {
        for (size_t i = 0; i < MaxTables; ++i) {
            RestoreMenuSlot(presents[i].slot, baseHooks[i], presents[i].original);
            RestoreMenuSlot(presents1[i].slot, hooks1[i], presents1[i].original);
        }
    }
    ReleaseSRWLockExclusive(&presentLock);
}

bool InstallMenuPresents(IDXGISwapChain* chain) noexcept {
    if (!chain) return false;
    Microsoft::WRL::ComPtr<IDXGISwapChain1> newer;
    chain->QueryInterface(IID_PPV_ARGS(&newer));
    AcquireSRWLockExclusive(&presentLock);
    bool installed = false;
    if (enabled) {
        // IDXGISwapChain::Present (8) and IDXGISwapChain1::Present1 (22).
        installed = Install(presents, baseHooks, &(*reinterpret_cast<void***>(chain))[8]);
        if (newer) {
            auto* table = *reinterpret_cast<void***>(newer.Get());
            installed |= Install(presents, baseHooks, &table[8]);
            installed |= Install(presents1, hooks1, &table[22]);
        }
    }
    ReleaseSRWLockExclusive(&presentLock);
    return installed;
}

bool InstallMenuPresentTable(void** table) noexcept {
    if (!table) return false;
    AcquireSRWLockExclusive(&presentLock);
    bool installed = false;
    if (enabled) {
        installed = Install(presents, baseHooks, table + 8);
        installed |= Install(presents1, hooks1, table + 22);
    }
    ReleaseSRWLockExclusive(&presentLock);
    return installed;
}
