#include "D3D12Menu.h"
#include "D3D11Menu.h"
#include "MenuHooks.h"
#include "StreamlineSwapChain.h"
#include <d3d12.h>
#include <d3d11on12.h>
#include <dxgi1_4.h>
#include <wrl/client.h>
#include <array>
#include <atomic>
#include <mutex>
#include <utility>
#include <cstring>
#include "../NativeGameRuntime/GlacierRenderQueue.h"

using Microsoft::WRL::ComPtr;
namespace {
using Create = HRESULT (STDMETHODCALLTYPE*)(IDXGIFactory*, IUnknown*, DXGI_SWAP_CHAIN_DESC*, IDXGISwapChain**);
using CreateHwnd = HRESULT (STDMETHODCALLTYPE*)(IDXGIFactory2*, IUnknown*, HWND, const DXGI_SWAP_CHAIN_DESC1*,
    const DXGI_SWAP_CHAIN_FULLSCREEN_DESC*, IDXGIOutput*, IDXGISwapChain1**);
using Resize1 = HRESULT (STDMETHODCALLTYPE*)(IDXGISwapChain3*, UINT, UINT, UINT, DXGI_FORMAT, UINT, const UINT*, IUnknown* const*);
constexpr size_t FactoryCreate = 10, FactoryCreateHwnd = 15, ChainResize1 = 39;
constexpr GUID QueueTag = {0xc1a0fb99, 0x4436, 0x4f8e, {0xb7,0x9b,0x29,0xde,0xbf,0x60,0xb6,0x0a}};
constexpr GUID QueuesResizedTag = {0x06e69922, 0x1ae4, 0x43a2, {0x82,0xa1,0xe9,0x1c,0x81,0xc9,0x67,0x2f}};
std::atomic<bool> active{false};
std::atomic<UINT64> sessionGeneration{0};
std::mutex hookMutex;

// Slots and downstream function pointers outlive outstanding and third-party
// chained calls, including after the visible session has been closed.
struct Slot { void** address = nullptr; void* original = nullptr; };
constexpr size_t MaxTables = 8;
using Slots = std::array<Slot, MaxTables>;
using Hooks = std::array<void*, MaxTables>;
Slots createSlots{}, hwndSlots{}, resizeSlots{};
void** Address(IUnknown* object, size_t index) { return &(*reinterpret_cast<void***>(object))[index]; }
bool Install(Slots& slots, const Hooks& replacements, IUnknown* object, size_t index)
{
    std::lock_guard lock(hookMutex);
    if (!active.load()) return false;
    void** address = Address(object, index);
    for (size_t i = 0; i < slots.size(); ++i) {
        auto& slot = slots[i];
        if (slot.address && slot.address != address) continue;
        slot.address = address;
        const bool installed = PatchMenuSlot(address, replacements[i], &slot.original);
        if (!installed && !slot.original) slot.address = nullptr;
        return installed;
    }
    return false;
}
void Restore(const Slots& slots, const Hooks& replacements)
{
    for (size_t i = 0; i < slots.size(); ++i) RestoreMenuSlot(slots[i].address, replacements[i], slots[i].original);
}
template<typename Function> Function Next(Slot& slot)
{
    return reinterpret_cast<Function>(InterlockedCompareExchangePointer(&slot.original, nullptr, nullptr));
}

// The tag is a non-owning cookie stored on the real swap chain. A recycled
// object address can never inherit another swap chain's queue. The cache owns
// only queues, so it cannot keep a swap chain or its buffers alive on resize.
std::mutex renderMutex;
struct Binding { UINT64 tag = 0; ComPtr<ID3D12CommandQueue> queue; };
std::array<Binding, 4> bindings;
UINT64 nextTag = 0;
unsigned resizesInFlight = 0;
bool overlappingResizes = false;
ComPtr<ID3D12CommandQueue> renderingQueue;
ComPtr<ID3D11Device> device11;
ComPtr<ID3D11DeviceContext> context;
ComPtr<ID3D11On12Device> interop;

void ClearRenderer()
{
    interop.Reset(); context.Reset(); device11.Reset(); renderingQueue.Reset();
}

UINT64 ReadTag(IDXGISwapChain* chain)
{
    UINT64 tag = 0; UINT size = sizeof(tag);
    return SUCCEEDED(chain->GetPrivateData(QueueTag, &size, &tag)) && size == sizeof(tag) ? tag : 0;
}
void BindQueue(IDXGISwapChain* chain, ID3D12CommandQueue* queue, bool known)
{
    // Caller holds renderMutex. Ignore previous observations of a different
    // queue even if installation or validation of its replacement fails.
    UINT64 previous = ReadTag(chain);
    for (auto& entry : bindings) if (entry.tag == previous && previous) entry = {};
    if (!known || !active.load()) { chain->SetPrivateData(QueueTag, 0, nullptr); return; }
    UINT64 tag = ++nextTag;
    if (SUCCEEDED(chain->SetPrivateData(QueueTag, sizeof(tag), &tag)))
        bindings[tag % bindings.size()] = { tag, queue };
}

bool Match(IDXGISwapChain* chain)
{
    DXGI_SWAP_CHAIN_DESC desc{};
    return active.load() && SUCCEEDED(chain->GetDesc(&desc)) && IsMenuTargetWindow(desc.OutputWindow);
}

template<size_t Index> HRESULT STDMETHODCALLTYPE OnResize1(IDXGISwapChain3* chain, UINT count, UINT width, UINT height,
    DXGI_FORMAT format, UINT flags, const UINT* nodes, IUnknown* const* queues)
{
    auto original = Next<Resize1>(resizeSlots[Index]);
    const auto generation = sessionGeneration.load();
    if (!active.load() || (!Match(chain) && !ReadTag(chain))) return original(chain, count, width, height, format, flags, nodes, queues);

    // The queues supplied to ResizeBuffers1 supersede those from creation.
    // A concurrent Present must not use the old binding during resizing.
    { std::lock_guard lock(renderMutex); if (++resizesInFlight > 1) overlappingResizes = true; }
    HRESULT hr = original(chain, count, width, height, format, flags, nodes, queues);
    std::lock_guard lock(renderMutex);
    const bool ambiguous = overlappingResizes;
    if (!--resizesInFlight) overlappingResizes = false;
    if (FAILED(hr)) return hr;
    if (ambiguous) {
        const uintptr_t unknown = 0;
        chain->SetPrivateData(QueuesResizedTag, sizeof(unknown), &unknown);
        BindQueue(chain, nullptr, false);
        return hr;
    }
    // A resize with no replacement queues retains the existing presentation binding.
    if (!queues) return hr;
    // Zero keeps the current number of buffers. The successful resize has
    // validated the explicit per-buffer queues for that retained count.
    if (!count && queues) {
        DXGI_SWAP_CHAIN_DESC1 updated{};
        if (SUCCEEDED(chain->GetDesc1(&updated))) count = updated.BufferCount;
    }
    // This backend supports a single presentation queue. A rotating set of
    // queues (e.g. alternate-frame rendering) is deliberately left unbound.
    ComPtr<ID3D12CommandQueue> queue;
    if (queues && count && count <= DXGI_MAX_SWAP_CHAIN_BUFFERS && queues[0] &&
        SUCCEEDED(queues[0]->QueryInterface(IID_PPV_ARGS(&queue)))) {
        for (UINT i = 1; i < count; ++i) {
            ComPtr<ID3D12CommandQueue> next;
            if (!queues[i] || FAILED(queues[i]->QueryInterface(IID_PPV_ARGS(&next))) || next.Get() != queue.Get()) {
                queue.Reset(); break;
            }
        }
    }
    // A new renderer session can recover WOA's queue after a same-queue resize.
    // Keep only a non-owning identity and compare it to the freshly retained
    // authoritative game queue. Zero blocks recovery for alternating queues.
    const auto observed = reinterpret_cast<uintptr_t>(queue.Get());
    chain->SetPrivateData(QueuesResizedTag, sizeof(observed), &observed);
    if (active.load() && sessionGeneration.load() == generation)
        BindQueue(chain, queue.Get(), count && count <= DXGI_MAX_SWAP_CHAIN_BUFFERS);
    return hr;
}
template<size_t... I> Hooks ResizeHooks(std::index_sequence<I...>) { return {reinterpret_cast<void*>(&OnResize1<I>)...}; }
const auto onResize = ResizeHooks(std::make_index_sequence<MaxTables>{});
bool ObserveResize(IDXGISwapChain3* chain)
{
    return Install(resizeSlots, onResize, chain, ChainResize1);
}
void ObserveCreated(IDXGISwapChain* chain, IUnknown* creationDevice, UINT64 generation)
{
    if (!chain || !creationDevice || !Match(chain)) return;
    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<IDXGISwapChain3> chain3;
    if (FAILED(creationDevice->QueryInterface(IID_PPV_ARGS(&queue))) ||
        FAILED(chain->QueryInterface(IID_PPV_ARGS(&chain3))) || !ObserveResize(chain3.Get())) return;
    InstallMenuPresents(chain);
    std::lock_guard lock(renderMutex);
    if (active.load() && sessionGeneration.load() == generation) BindQueue(chain, queue.Get(), true);
}
template<size_t Index> HRESULT STDMETHODCALLTYPE OnCreate(IDXGIFactory* factory, IUnknown* device, DXGI_SWAP_CHAIN_DESC* desc, IDXGISwapChain** out)
{
    auto generation = sessionGeneration.load();
    HRESULT hr = Next<Create>(createSlots[Index])(factory, device, desc, out);
    if (SUCCEEDED(hr) && out) ObserveCreated(*out, device, generation);
    return hr;
}
template<size_t Index> HRESULT STDMETHODCALLTYPE OnCreateHwnd(IDXGIFactory2* factory, IUnknown* device, HWND window, const DXGI_SWAP_CHAIN_DESC1* desc,
    const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fullscreen, IDXGIOutput* output, IDXGISwapChain1** out)
{
    auto generation = sessionGeneration.load();
    HRESULT hr = Next<CreateHwnd>(hwndSlots[Index])(factory, device, window, desc, fullscreen, output, out);
    if (SUCCEEDED(hr) && out && IsMenuTargetWindow(window)) ObserveCreated(*out, device, generation);
    return hr;
}
template<size_t... I> Hooks CreateHooks(std::index_sequence<I...>) { return {reinterpret_cast<void*>(&OnCreate<I>)...}; }
template<size_t... I> Hooks HwndHooks(std::index_sequence<I...>) { return {reinterpret_cast<void*>(&OnCreateHwnd<I>)...}; }
const auto onCreate = CreateHooks(std::make_index_sequence<MaxTables>{});
const auto onHwnd = HwndHooks(std::make_index_sequence<MaxTables>{});
std::atomic<uintptr_t> glacierDeviceSlot{};
// A running WOA mission normally created the chain before attachment. Use
// the queue passed to CreateSwapChain for this exact, currently presenting chain.
void TryGlacierQueue(IDXGISwapChain3* chain, ID3D12Device* device, IDXGISwapChain* presentingChain)
{
    const auto slot = glacierDeviceSlot.load();
    if (!slot) return;
    uintptr_t resizedQueue{}; UINT size = sizeof(resizedQueue);
    const bool resized = SUCCEEDED(chain->GetPrivateData(QueuesResizedTag, &size, &resizedQueue));
    if (resized && (!resizedQueue || size != sizeof(resizedQueue))) return;
    ComPtr<IUnknown> candidate;
    candidate.Attach(GlacierPresentation::QueueForPresent(slot, presentingChain));
    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<IUnknown> queueDevice, swapDevice;
    if (candidate && SUCCEEDED(candidate.As(&queue)) && (!resized || resizedQueue == reinterpret_cast<uintptr_t>(queue.Get())) &&
        queue->GetDesc().Type == D3D12_COMMAND_LIST_TYPE_DIRECT &&
        SUCCEEDED(queue->GetDevice(IID_PPV_ARGS(&queueDevice))) && SUCCEEDED(device->QueryInterface(IID_PPV_ARGS(&swapDevice))) &&
        queueDevice.Get() == swapDevice.Get()) BindQueue(chain, queue.Get(), true);
}

bool EnsureRenderer(ID3D12CommandQueue* queue)
{
    if (renderingQueue.Get() == queue) return true;
    ClearRenderer();
    ComPtr<ID3D12Device> device12;
    if (FAILED(queue->GetDevice(IID_PPV_ARGS(&device12))) || device12->GetNodeCount() != 1 ||
        queue->GetDesc().Type != D3D12_COMMAND_LIST_TYPE_DIRECT) return false;
    IUnknown* queues[] = {queue};
    if (FAILED(D3D11On12CreateDevice(device12.Get(), 0, nullptr, 0, queues, 1, 0, &device11, &context, nullptr)) ||
        FAILED(device11.As(&interop))) { ClearRenderer(); return false; }
    renderingQueue = queue;
    return true;
}
} // namespace

void SetGlacierDeviceSlot(uintptr_t slot) noexcept {
    glacierDeviceSlot.store(slot);
}

bool ObserveGlacierPresentation() noexcept {
    const auto slot = glacierDeviceSlot.load();
    if (!slot) return false;
    const auto before = GlacierPresentation::ReadPresentation(slot);
    const auto table = GlacierPresentation::Pointer(before.chain);
    const auto dxgi = GetModuleHandleW(L"dxgi.dll");
    if (!StreamlinePresentation::PresentTable(reinterpret_cast<void**>(table)) ||
        !GlacierPresentation::RuntimeVtable(GlacierPresentation::Pointer(before.factory), dxgi)) return false;
    const auto after = GlacierPresentation::ReadPresentation(slot, before.chain);
    if (before.device != after.device || before.wrapper != after.wrapper || before.factory != after.factory) return false;
    // The verified chain stores an IDXGISwapChain3, optionally NVIDIA's proxy.
    // Patch only known image tables here. Native-interface COM calls are deferred
    // until Present owns the live proxy, never performed by this watchdog.
    return InstallMenuPresentTable(reinterpret_cast<void**>(table));
}

bool InstallD3D12MenuHooks(IDXGIFactory1* factory) noexcept
{
    if (!factory) return false;
    ++sessionGeneration;
    active.store(true);
    ComPtr<IDXGIFactory2> factory2;
    bool installed = Install(createSlots, onCreate, factory, FactoryCreate);
    if (SUCCEEDED(factory->QueryInterface(IID_PPV_ARGS(&factory2)))) {
        installed |= Install(createSlots, onCreate, factory2.Get(), FactoryCreate);
        installed |= Install(hwndSlots, onHwnd, factory2.Get(), FactoryCreateHwnd);
    }
    return installed;
}
void ResetD3D12Menu() noexcept
{
    std::lock_guard lock(renderMutex);
    ClearRenderer();
}
void DeactivateD3D12MenuHooks() noexcept
{
    active.store(false);
    {
        std::lock_guard lock(hookMutex);
        Restore(createSlots, onCreate); Restore(hwndSlots, onHwnd); Restore(resizeSlots, onResize);
    }
    std::lock_guard lock(renderMutex);
    ClearRenderer(); bindings = {};
}

int DrawD3D12Menu(IDXGISwapChain* chain, OverlayLayers& layers, IDXGISwapChain* presentingChain) noexcept
{
    ComPtr<IDXGISwapChain3> chain3;
    ComPtr<ID3D12Device> device12;
    if (FAILED(chain->GetDevice(IID_PPV_ARGS(&device12))) || FAILED(chain->QueryInterface(IID_PPV_ARGS(&chain3)))) return -1;
    if (!ObserveResize(chain3.Get())) return -1;
    std::lock_guard lock(renderMutex);
    if (resizesInFlight) return 0;
    UINT64 tag = ReadTag(chain);
    // A previous trainer session can leave its cookie on a still-live chain.
    // Only a binding present in this session's cache proves queue ownership.
    if (active.load() && (!tag || bindings[tag % bindings.size()].tag != tag)) {
        TryGlacierQueue(chain3.Get(), device12.Get(), presentingChain ? presentingChain : chain);
        tag = ReadTag(chain);
    }
    const auto& binding = bindings[tag % bindings.size()];
    if (!active.load() || !tag || binding.tag != tag) return -2;
    if (!binding.queue || !EnsureRenderer(binding.queue.Get())) return -1;

    ComPtr<ID3D12Resource> back;
    if (FAILED(chain->GetBuffer(chain3->GetCurrentBackBufferIndex(), IID_PPV_ARGS(&back)))) return -1;
    auto desc = back->GetDesc();
    if (desc.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || desc.SampleDesc.Count != 1 ||
        (desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM && desc.Format != DXGI_FORMAT_R8G8B8A8_UNORM)) return -1;
    // Each wrapper lives for exactly this Present. 11-on-12 owns the upload
    // command lifetime, restores PRESENT and flushes on the game's exact queue.
    D3D11_RESOURCE_FLAGS flags{};
    if (layers.script) flags.BindFlags = D3D11_BIND_RENDER_TARGET;
    ComPtr<ID3D11Texture2D> wrapped;
    if (FAILED(interop->CreateWrappedResource(back.Get(), &flags, D3D12_RESOURCE_STATE_PRESENT,
        D3D12_RESOURCE_STATE_PRESENT, IID_PPV_ARGS(&wrapped)))) return -1;
    ID3D11Resource* resources[] = { wrapped.Get() };
    // A newly created wrapped resource is already considered acquired.
    PaintOverlayLayers(device11.Get(), context.Get(), wrapped.Get(), layers);
    interop->ReleaseWrappedResources(resources, 1);
    wrapped.Reset(); back.Reset();
    context->Flush();
    if (FAILED(device12->GetDeviceRemovedReason())) return -1;
    return 12;
}
