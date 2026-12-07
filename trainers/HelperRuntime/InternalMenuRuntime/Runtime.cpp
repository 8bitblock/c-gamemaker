#include "D3D11Menu.h"
#include "D3D9Menu.h"
#include "D3D12Menu.h"
#include "MenuHooks.h"
#include "MenuPresent.h"
#include "MenuProtocol.h"
#include "OpenGLMenu.h"
#include "ScriptDrawing.h"
#include "StreamlineSwapChain.h"
#include <wrl/client.h>
#include <atomic>
#include <cstring>
#include <cwchar>
#include <memory>
#include <string>
#include <vector>
#include "../NativeGameRuntime/GlacierRenderQueue.h"

using Microsoft::WRL::ComPtr;

namespace {
class ExclusiveLock {
    SRWLOCK& lock;
public:
    explicit ExclusiveLock(SRWLOCK& target) noexcept : lock(target) { AcquireSRWLockExclusive(&lock); }
    ~ExclusiveLock() { ReleaseSRWLockExclusive(&lock); }
};

struct Session {
    std::wstring name;
    MenuHeader* header{};
    DrawingHeader* drawing{};
    HANDLE owner{};
    std::uint64_t generation{};
    UINT width{}, height{};
    LONG sequence{};
    bool graphicsUsed{};
    bool dxHooks{}, dx9Hooks{}, glHooks{};
    ULONGLONG nextHookAttempt{};
    std::vector<std::uint8_t> pixels, staging;
    std::vector<DrawingCommand> commands;
    LONG drawSequence{};
    double drawWidth{}, drawHeight{};
    ~Session() {
        if (header) UnmapViewOfFile(header);
        if (owner) CloseHandle(owner);
    }
};

SRWLOCK sessionLock = SRWLOCK_INIT;
SRWLOCK startStopLock = SRWLOCK_INIT;
std::unique_ptr<Session> current;
std::uint64_t generation{};
std::atomic<HWND> targetWindow{};

LONG Read(LONG& field) noexcept { return InterlockedCompareExchange(&field, 0, 0); }
LONG64 Read(LONG64& field) noexcept { return InterlockedCompareExchange64(&field, 0, 0); }
HWND Window(MenuHeader& header) noexcept { return reinterpret_cast<HWND>(static_cast<UINT_PTR>(Read(header.window))); }
bool Fresh(MenuHeader& header) noexcept {
    const LONG64 beat = Read(header.heartbeat);
    return beat > 0 && GetTickCount64() - static_cast<ULONGLONG>(beat) <= MenuLifetimeMs;
}
bool OwnWindow(HWND window) noexcept {
    DWORD pid{};
    return window && GetWindowThreadProcessId(window, &pid) && pid == GetCurrentProcessId();
}

bool StablePixels(Session& session) {
    auto& header = *session.header;
    const LONG sequence = Read(header.sequence);
    if (sequence <= 0 || (sequence & 1)) return false;
    if (sequence == session.sequence) return true;
    const UINT width = header.width, height = header.height;
    if (!width || width > MenuMaxSide || !height || height > MenuMaxSide) return false;
    const size_t bytes = static_cast<size_t>(width) * height * 4;
    session.staging.resize(bytes);
    std::memcpy(session.staging.data(), &header + 1, bytes);
    if (Read(header.sequence) != sequence) return false;
    session.staging.swap(session.pixels);
    session.width = width;
    session.height = height;
    session.sequence = sequence;
    return true;
}

void ClearReceipt(LONG& status, LONG64& drawn) noexcept {
    InterlockedExchange(&status, 0);
    InterlockedExchange64(&drawn, 0);
}

bool DrawingLive(DrawingHeader& drawing) noexcept {
    const auto now = static_cast<LONG64>(GetTickCount64());
    const auto expires = Read(drawing.expires);
    return expires > now && expires <= now + 2000 && drawing.count > 0;
}

bool ReadScriptFrame(Session& session, DrawingFrameView& frame) {
    auto* header = session.drawing;
    if (!header || !DrawingLive(*header)) return false;
    const auto sequence = Read(header->sequence);
    if (sequence <= 0 || (sequence & 1)) return false;
    const auto expires = Read(header->expires);
    const LONG epoch = Read(header->runEpoch);
    if (sequence != session.drawSequence) {
        const auto count = header->count;
        const auto width = header->width, height = header->height;
        if (!count || count > DrawingMaxCommands || !(width >= 1 && width <= 32768 && height >= 1 && height <= 32768))
            return false;
        session.drawSequence = 0;
        session.commands.resize(count);
        std::memcpy(session.commands.data(), header + 1, count * sizeof(DrawingCommand));
        if (Read(header->sequence) != sequence) return false;
        for (const auto& command : session.commands) if (!ValidDrawingCommand(command)) return false;
        session.drawWidth = width; session.drawHeight = height; session.drawSequence = sequence;
    }
    frame = {session.drawWidth, session.drawHeight, static_cast<UINT>(session.commands.size()), sequence,
        session.generation, session.commands.data(), expires, header, epoch};
    return Read(header->sequence) == sequence;
}

void ReleaseGraphics(Session& session) noexcept {
    if (session.graphicsUsed) {
        ResetD3D11Menu();
        ResetD3D12Menu();
        ResetOpenGLMenu();
        session.graphicsUsed = false;
    }
}

// Serialized with Start and the watchdog. DXGI callbacks never acquire startStopLock.
void CloseSession() noexcept {
    {
        ExclusiveLock sessionGuard(sessionLock);
        targetWindow.store(nullptr);
        if (current) {
            ClearReceipt(current->header->status, current->header->lastDrawn);
            if (current->drawing) ClearReceipt(current->drawing->status, current->drawing->lastDrawn);
            ReleaseGraphics(*current);
            current.reset();
        }
    }
    EnableMenuPresents(false);
    SetGlacierDeviceSlot(0);
    DeactivateD3D12MenuHooks();
    DeactivateD3D9MenuHooks();
    DeactivateOpenGLMenuHooks();
}

void ConfigurePresentation(Session& session);

DWORD WINAPI WatchOwner(void* cookie) noexcept {
    const auto mine = reinterpret_cast<UINT_PTR>(cookie);
    for (;;) {
        Sleep(160);
        ExclusiveLock startup(startStopLock);
        if (!current || current->generation != mine) return 0;
        auto& header = *current->header;
        if (WaitForSingleObject(current->owner, 0) == WAIT_TIMEOUT && Read(header.heartbeat) != 0) {
            // startStopLock keeps the mapping alive. Avoid competing with an active Present
            // just to poll the owner; take the rendering lock only to retire idle resources.
            HWND window = Window(header);
            targetWindow.store(OwnWindow(window) ? window : nullptr);
            const bool fresh = Fresh(header);
            const bool menu = fresh && Read(header.visible) == 1;
            const bool script = fresh && current->drawing && DrawingLive(*current->drawing);
            if (menu || script) ConfigurePresentation(*current);
            if (!menu) ClearReceipt(header.status, header.lastDrawn);
            if (current->drawing && !script) ClearReceipt(current->drawing->status, current->drawing->lastDrawn);
            if (!menu && !script) { ExclusiveLock guard(sessionLock); ReleaseGraphics(*current); }
            continue;
        }
        CloseSession();
        return 0;
    }
}

bool HookDirectX(bool glacier) {
    // The probe obtains DXGI's public COM methods even for chains created
    // before attach. It never shows a window or presents a frame.
    EnableMenuPresents(true);
    ComPtr<IDXGIFactory1> factory;
    const bool factoryHook = SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))) && InstallD3D12MenuHooks(factory.Get());
    // Prefer the game's existing chain. The generic D3D11 probe can expose a
    // different DXGI vtable and is unnecessary for a verified WOA presenter.
    if (factory && glacier && ObserveGlacierPresentation()) return true;
    HWND probe = CreateWindowExW(0, L"STATIC", nullptr, WS_POPUP, 0, 0, 8, 8, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (!probe) return factoryHook;
    DXGI_SWAP_CHAIN_DESC desc{};
    desc.BufferDesc.Width = desc.BufferDesc.Height = 8;
    desc.BufferDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.SampleDesc.Count = desc.BufferCount = 1;
    desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    desc.OutputWindow = probe;
    desc.Windowed = TRUE;
    bool presentHook = false;
    for (auto driver : {D3D_DRIVER_TYPE_WARP, D3D_DRIVER_TYPE_HARDWARE}) {
        ComPtr<IDXGISwapChain> chain;
        if (SUCCEEDED(D3D11CreateDeviceAndSwapChain(nullptr, driver, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION,
                &desc, &chain, nullptr, nullptr, nullptr)) && InstallMenuPresents(chain.Get())) {
            presentHook = true;
            // Hardware and WARP may expose different public presentation tables.
            // Install both so attaching after a hardware swap chain was created
            // does not depend on the first successful software probe.
        }
    }
    DestroyWindow(probe);
    return presentHook || factoryHook;
}

void ConfigurePresentation(Session& session) {
    const ULONGLONG now = GetTickCount64();
    if (now < session.nextHookAttempt) return;
    session.nextHookAttempt = now + 1500;
    const LONG renderer = Read(session.header->renderer);
    const bool glacier = (renderer == 0 || renderer == 12) && session.header->glacierLayout == 1;
    if (!session.dxHooks && (renderer == 0 || renderer == 11 || renderer == 12)) session.dxHooks = HookDirectX(glacier);
    else if (glacier) ObserveGlacierPresentation();
    if (!session.dx9Hooks && (renderer == 0 || renderer == 9)) session.dx9Hooks = InstallD3D9MenuHooks();
    if (!session.glHooks && (renderer == 0 || renderer == MenuOpenGL)) {
        session.glHooks = InstallOpenGLMenuHooks(Window(*session.header));
    }
}

DWORD StartMenu(const wchar_t* name) {
    constexpr size_t prefixLength = _countof(MenuMapPrefix) - 1, nameLength = prefixLength + 32;
    if (!name || wcsnlen_s(name, nameLength + 1) != nameLength || wcsncmp(name, MenuMapPrefix, prefixLength)) return ERROR_INVALID_NAME;
    for (size_t i = prefixLength; i < nameLength; ++i) {
        const auto ch = name[i];
        if (!(ch >= L'0' && ch <= L'9') && !(ch >= L'a' && ch <= L'f') && !(ch >= L'A' && ch <= L'F')) return ERROR_INVALID_NAME;
    }
    auto next = std::make_unique<Session>();
    next->name = name;
    HANDLE section = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, name);
    if (!section) return GetLastError();
    next->header = static_cast<MenuHeader*>(MapViewOfFile(section, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, MenuMappingSize));
    if (next->header && next->header->version == DrawingProtocolVersion) {
        UnmapViewOfFile(next->header);
        next->header = static_cast<MenuHeader*>(MapViewOfFile(section, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, DrawingMappingSize));
        if (next->header) next->drawing = reinterpret_cast<DrawingHeader*>(reinterpret_cast<BYTE*>(next->header) + MenuMappingSize);
    }
    const DWORD mappingError = next->header ? ERROR_SUCCESS : GetLastError();
    CloseHandle(section);
    if (mappingError) return mappingError;
    auto& header = *next->header;
    if (header.magic != MenuMagic || !header.ownerPid || !OwnWindow(Window(header)) || Read(header.heartbeat) <= 0) return ERROR_INVALID_DATA;
    next->owner = OpenProcess(SYNCHRONIZE, FALSE, header.ownerPid);
    if (!next->owner) return GetLastError();
    if (WaitForSingleObject(next->owner, 0) != WAIT_TIMEOUT) return ERROR_PROCESS_ABORTED;

    ExclusiveLock startup(startStopLock);
    {
        ExclusiveLock guard(sessionLock);
        if (current && current->name == name) return ERROR_SUCCESS;
        if (current && current->header->ownerPid != header.ownerPid && Fresh(*current->header) &&
            WaitForSingleObject(current->owner, 0) == WAIT_TIMEOUT) return ERROR_BUSY;
    }
    // A detour can still be on another thread's stack at the moment its slot
    // is restored. Pin our tiny thunk module before publishing any callbacks.
    HMODULE pinned{};
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
            reinterpret_cast<LPCWSTR>(&StartMenu), &pinned)) return GetLastError();
    CloseSession();
    HMODULE game = GetModuleHandleW(nullptr);
    if (header.version == DrawingProtocolVersion && header.glacierLayout == 1 && game == GetModuleHandleW(L"HITMAN3.exe"))
        SetGlacierDeviceSlot(GlacierPresentation::DeviceSlot(reinterpret_cast<uintptr_t>(game)));
    {
        ExclusiveLock guard(sessionLock);
        next->generation = ++generation;
        targetWindow.store(Window(header));
        current = std::move(next);
    }
    ConfigurePresentation(*current);
    HANDLE watchdog = CreateThread(nullptr, 0, WatchOwner, reinterpret_cast<void*>(static_cast<UINT_PTR>(generation)), 0, nullptr);
    if (!watchdog) {
        DWORD error = GetLastError();
        CloseSession();
        return error;
    }
    CloseHandle(watchdog);
    return ERROR_SUCCESS;
}
}

bool IsGameDrawable(HWND gameWindow, HWND drawable) noexcept {
    DWORD pid{};
    if (!gameWindow || !drawable || !GetWindowThreadProcessId(drawable, &pid) || pid != GetCurrentProcessId()) return false;
    if (gameWindow == drawable) return true;
    if (!IsChild(gameWindow, drawable) || !IsWindowVisible(drawable)) return false;
    RECT root{}, area{};
    if (!GetClientRect(gameWindow, &root) || !GetClientRect(drawable, &area) || IsRectEmpty(&root)) return false;
    // Only a child covering the entire tracked client is its render surface.
    // Reject inspector panels, previews and unrelated windows in the process.
    SetLastError(0);
    if (!MapWindowPoints(drawable, gameWindow, reinterpret_cast<POINT*>(&area), 2) && GetLastError()) return false;
    return EqualRect(&root, &area) != FALSE;
}

bool IsMenuTargetWindow(HWND window) noexcept { return IsGameDrawable(targetWindow.load(), window); }

namespace {
template<typename Draw>
MenuSubmission BeforePresent(HWND window, LONG requestedBackend, Draw draw) noexcept {
    MenuSubmission submitted{};
    if (!targetWindow.load() || !TryAcquireSRWLockExclusive(&sessionLock)) return submitted;
    try {
        if (current) {
            auto& header = *current->header;
            const LONG renderer = Read(header.renderer);
            if ((!renderer || requestedBackend == renderer) && window == Window(header) && Fresh(header) && IsForegroundDrawingWindow(window)) {
                OverlayLayers layers;
                MenuFrame menu{};
                if (Read(header.visible) == 1 && StablePixels(*current)) {
                    menu = {current->width, current->height, current->sequence, current->generation, current->pixels.data()};
                    layers.menu = &menu;
                }
                DrawingFrameView script{};
                if (ReadScriptFrame(*current, script)) layers.script = &script;
                int backend = 0;
                if (layers.menu || layers.script) {
                    current->graphicsUsed = true;
                    backend = draw(layers);
                }
                submitted = {current->generation, window, 0, backend, 0};
                if (layers.menu) {
                    if (backend > 0 && layers.menuResult > 0) submitted.sequence = menu.sequence;
                    else InterlockedExchange(&header.status, backend <= 0 ? backend : layers.menuResult);
                }
                if (layers.script) {
                    if (backend > 0 && layers.scriptResult > 0) {
                        submitted.drawingSequence = layers.paintedSequence;
                        submitted.drawingEpoch = script.runEpoch;
                        submitted.drawingExpires = layers.paintedExpires;
                    }
                    else InterlockedExchange(&current->drawing->status, backend <= 0 ? backend : layers.scriptResult);
                }
            }
        }
    } catch (...) {
        // Allocation failure or device removal must never escape into the game's presenter.
        if (current) {
            if (Read(current->header->visible) == 1) InterlockedExchange(&current->header->status, -1);
            if (current->drawing && DrawingLive(*current->drawing)) InterlockedExchange(&current->drawing->status, -1);
        }
    }
    ReleaseSRWLockExclusive(&sessionLock);
    return submitted;
}
}

MenuSubmission DrawMenuBeforePresent(IDXGISwapChain* chain, bool fullFrame) noexcept {
    ComPtr<IDXGISwapChain> native;
    if (!StreamlinePresentation::Resolve(chain, native)) return {};
    DXGI_SWAP_CHAIN_DESC desc{};
    HWND game = targetWindow.load();
    if (!game || FAILED(native->GetDesc(&desc)) || !IsGameDrawable(game, desc.OutputWindow)) return {};
    ComPtr<ID3D11Device> device;
    const bool dx11 = SUCCEEDED(native->GetDevice(IID_PPV_ARGS(&device)));
    return BeforePresent(game, dx11 ? 11 : 12, [&](OverlayLayers& layers) {
        if (!fullFrame || (desc.Flags & (DXGI_SWAP_CHAIN_FLAG_RESTRICTED_CONTENT | DXGI_SWAP_CHAIN_FLAG_DISPLAY_ONLY | DXGI_SWAP_CHAIN_FLAG_HW_PROTECTED))) return -1;
        return dx11 ? DrawD3D11Menu(native.Get(), device.Get(), layers) : DrawD3D12Menu(native.Get(), layers, chain);
    });
}

MenuSubmission DrawMenuBeforeSwap(HDC dc) noexcept {
    const HWND game = targetWindow.load();
    if (!game) return {};
    const HWND drawable = WindowFromDC(dc);
    if (!IsGameDrawable(game, drawable)) return {};
    return BeforePresent(game, MenuOpenGL, [&](OverlayLayers& layers) {
        RECT bounds{};
        if (!GetClientRect(drawable, &bounds) || bounds.right <= 0 || bounds.bottom <= 0) return -1;
        return DrawOpenGLMenu(dc, bounds.right, bounds.bottom, true, layers);
    });
}

MenuSubmission DrawMenuBeforeD3D9Present(IDirect3DSwapChain9* chain, HWND overrideWindow) noexcept {
    const HWND game = targetWindow.load();
    D3DPRESENT_PARAMETERS desc{};
    if (!game || !chain || FAILED(chain->GetPresentParameters(&desc)) ||
        !IsGameDrawable(game, overrideWindow ? overrideWindow : desc.hDeviceWindow)) return {};
    return BeforePresent(game, 9, [&](OverlayLayers& layers) {
        if (desc.Flags & (D3DPRESENTFLAG_RESTRICTED_CONTENT | D3DPRESENTFLAG_RESTRICT_SHARED_RESOURCE_DRIVER)) return -1;
        ComPtr<IDirect3DDevice9> device;
        ComPtr<IDirect3DSurface9> buffer;
        if (FAILED(chain->GetDevice(&device)) || FAILED(chain->GetBackBuffer(0, D3DBACKBUFFER_TYPE_MONO, &buffer))) return -1;
        return DrawD3D9Menu(device.Get(), buffer.Get(), layers);
    });
}

void ConfirmMenuPresent(const MenuSubmission& submission, HRESULT result) noexcept {
    if ((!submission.sequence && !submission.drawingSequence) || result != S_OK || !TryAcquireSRWLockExclusive(&sessionLock)) return;
    if (current && current->generation == submission.generation) {
        auto& header = *current->header;
        const LONG renderer = Read(header.renderer);
        if ((!renderer || renderer == submission.backend) && Window(header) == submission.window && Fresh(header)) {
            const auto now = static_cast<LONG64>(GetTickCount64());
            if (submission.sequence && Read(header.visible) == 1 && Read(header.sequence) == submission.sequence) {
                InterlockedExchange64(&header.lastDrawn, now);
                InterlockedExchange(&header.status, submission.backend);
            }
            auto* drawing = current->drawing;
            if (submission.drawingSequence && drawing && submission.drawingExpires > now && DrawingLive(*drawing) &&
                (submission.drawingEpoch ? Read(drawing->runEpoch) == submission.drawingEpoch : Read(drawing->sequence) == submission.drawingSequence)) {
                InterlockedExchange64(&drawing->lastDrawn, now);
                InterlockedExchange(&drawing->status, submission.backend);
            }
        }
    }
    ReleaseSRWLockExclusive(&sessionLock);
}

extern "C" __declspec(dllexport) DWORD WINAPI Start(const wchar_t* name) noexcept {
    try { return StartMenu(name); }
    catch (...) { return ERROR_NOT_ENOUGH_MEMORY; }
}
