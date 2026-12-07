// Owned test proxy only. Built into fixtures/sl.interposer.dll, never the renderer.
#include "StreamlineSwapChain.h"
#include <dxgi1_4.h>
#include <array>
#include <atomic>
#include <new>

namespace {
struct Proxy { void* const* table; std::atomic<ULONG> references{1}; IDXGISwapChain3* native; };
std::atomic<ULONG> nativeQueries{};
ULONG STDMETHODCALLTYPE Add(Proxy* self) { return ++self->references; }
ULONG STDMETHODCALLTYPE Release(Proxy* self) {
    const ULONG remaining = --self->references;
    if (!remaining) { self->native->Release(); delete self; }
    return remaining;
}
HRESULT STDMETHODCALLTYPE Query(Proxy* self, REFIID iid, void** out) {
    if (!out) return E_POINTER;
    *out = nullptr;
    if (iid == StreamlinePresentation::NativeInterface) {
        ++nativeQueries; self->native->AddRef(); *out = self->native; return S_OK;
    }
    if (iid == __uuidof(IUnknown) || iid == __uuidof(IDXGISwapChain) || iid == __uuidof(IDXGISwapChain1) ||
        iid == __uuidof(IDXGISwapChain2) || iid == __uuidof(IDXGISwapChain3)) {
        Add(self); *out = self; return S_OK;
    }
    return E_NOINTERFACE;
}
HRESULT STDMETHODCALLTYPE Present(Proxy* self, UINT interval, UINT flags) { return self->native->Present(interval, flags); }
HRESULT STDMETHODCALLTYPE Present1(Proxy* self, UINT interval, UINT flags, const DXGI_PRESENT_PARAMETERS* parameters) {
    return self->native->Present1(interval, flags, parameters);
}
const std::array<void*, 40> table = [] {
    std::array<void*, 40> result{};
    result[0] = reinterpret_cast<void*>(&Query); result[1] = reinterpret_cast<void*>(&Add); result[2] = reinterpret_cast<void*>(&Release);
    result[8] = reinterpret_cast<void*>(&Present); result[22] = reinterpret_cast<void*>(&Present1);
    return result;
}();
}
extern "C" __declspec(dllexport) int slGetNativeInterface(void* object, void** out) {
    return object && SUCCEEDED(Query(static_cast<Proxy*>(object), StreamlinePresentation::NativeInterface, out)) ? 0 : 1;
}
extern "C" __declspec(dllexport) IUnknown* MenuProxyFixtureCreate(IDXGISwapChain3* native) {
    if (!native) return nullptr;
    auto* proxy = new (std::nothrow) Proxy{table.data(), 1, native};
    if (!proxy) return nullptr;
    native->AddRef(); return reinterpret_cast<IUnknown*>(proxy);
}
extern "C" __declspec(dllexport) ULONG MenuProxyFixtureQueries() { return nativeQueries.load(); }
