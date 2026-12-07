// Runs the production runtime against owned WARP swap chains. Pixels are read
// back from the game's GPU back buffers, independently of the runtime status.
#include "MenuProtocol.h"
#include "MenuPresent.h"
#include "D3D12Menu.h"
#include "D3D11Menu.h"
#include "D3D9Menu.h"
#include "MenuHooks.h"
#include "DrawingRaster.h"
#include "StreamlineSwapChain.h"
#include <d3d11.h>
#include <d3d12.h>
#include <d3d12sdklayers.h>
#include <dxgi1_4.h>
#include <wrl/client.h>
#include <array>
#include <cstdio>
#include <cstring>
#include <stdexcept>
#include <string>
#include <vector>

using Microsoft::WRL::ComPtr;
extern "C" DWORD WINAPI Start(const wchar_t*) noexcept;
void TestOpenGLMemory();
// Only the background fixture links this window policy. The production DLL
// links MenuWindow.cpp. Graphics, mapped-frame validation and hooks are identical.
bool IsForegroundDrawingWindow(HWND window) noexcept {
    DWORD pid{};
    return window && GetWindowThreadProcessId(window, &pid) && pid == GetCurrentProcessId();
}
namespace {
bool backgroundOnly{};
void Check(bool ok, const char* what) { if (!ok) throw std::runtime_error(what); }
void Hr(HRESULT hr, const char* what)
{
    if (FAILED(hr)) { char message[192]; sprintf_s(message, "%s (HRESULT 0x%08lX)", what, hr); throw std::runtime_error(message); }
}
struct Window {
    HWND handle = CreateWindowExW(WS_EX_TOOLWINDOW | (backgroundOnly ? WS_EX_NOACTIVATE : 0), L"STATIC", L"Trainer Studio rendering fixture",
        WS_POPUP, 40, 40, 128, 104, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
    Window() { Check(handle != nullptr, "Could not create owned game window."); }
    HWND previous{};
    ~Window()
    {
        if (GetForegroundWindow() == handle && previous && IsWindow(previous)) SetForegroundWindow(previous);
        DestroyWindow(handle);
    }
    void Focus()
    {
        if (backgroundOnly) return; // Keep the fixture HWND hidden and leave desktop focus untouched.
        previous = GetForegroundWindow();
        ShowWindow(handle, SW_SHOW);
        DWORD topThread = GetWindowThreadProcessId(GetForegroundWindow(), nullptr), here = GetCurrentThreadId();
        const bool linked = topThread && topThread != here && AttachThreadInput(here, topThread, TRUE);
        BringWindowToTop(handle); SetForegroundWindow(handle); SetActiveWindow(handle);
        if (linked) AttachThreadInput(here, topThread, FALSE);
        MSG msg;
        while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) { TranslateMessage(&msg); DispatchMessageW(&msg); }
        Check(GetForegroundWindow() == handle, "The graphics fixture needs the foreground on an interactive desktop.");
    }
};

struct Mapping {
    std::wstring name;
    HANDLE section{};
    MenuHeader* view{};
    DrawingHeader* drawing{};
    explicit Mapping(HWND window, UINT number, bool extended = true)
    {
        wchar_t id[33];
        swprintf_s(id, L"%08lx%016llx%08x", GetCurrentProcessId(), GetTickCount64(), number);
        name = MenuMapPrefix + std::wstring(id);
        const auto bytes = extended ? DrawingMappingSize : MenuMappingSize;
        section = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, static_cast<DWORD>(bytes), name.c_str());
        Check(section && GetLastError() != ERROR_ALREADY_EXISTS, "Could not create owned menu mapping.");
        view = static_cast<MenuHeader*>(MapViewOfFile(section, FILE_MAP_ALL_ACCESS, 0, 0, bytes));
        Check(view != nullptr, "Could not map menu frame.");
        view->magic = MenuMagic; view->ownerPid = GetCurrentProcessId(); view->window = reinterpret_cast<LONG64>(window);
        if (extended) {
            view->version = DrawingProtocolVersion;
            drawing = reinterpret_cast<DrawingHeader*>(reinterpret_cast<BYTE*>(view) + MenuMappingSize);
        }
        Pixels(0xc74218); Show();
    }
    ~Mapping()
    {
        if (view) { InterlockedExchange64(&view->heartbeat, 0); UnmapViewOfFile(view); }
        if (section) CloseHandle(section);
    }
    void Show() { InterlockedExchange64(&view->heartbeat, GetTickCount64()); InterlockedExchange(&view->visible, 1); }
    void Hide() { InterlockedExchange(&view->visible, 0); }
    void Pixels(DWORD rgb, UINT width = 24, UINT height = 16, DWORD corner = 0)
    {
        InterlockedIncrement(&view->sequence);
        view->width = width; view->height = height;
        auto* pixels = reinterpret_cast<DWORD*>(view + 1);
        for (UINT y = 0; y < height; ++y) for (UINT x = 0; x < width; ++x) {
            bool cornerPixel = corner && x >= width / 2 && y >= height / 2;
            pixels[y * width + x] = 0xff000000 | (cornerPixel ? corner : rgb);
        }
        InterlockedIncrement(&view->sequence);
    }
    LONG Status() const { return InterlockedCompareExchange(&view->status, 0, 0); }
    void PublishDrawing() {
        InterlockedIncrement(&drawing->sequence);
        drawing->width = drawing->height = 100; drawing->count = 4; drawing->runEpoch = 1;
        DrawingCommand* c = reinterpret_cast<DrawingCommand*>(drawing + 1);
        for (unsigned i = 0; i < 4; ++i) { c[i] = {}; c[i].fontSize = 14; c[i].thickness = 2; }
        c[0].kind = DrawingKind::Box; c[0].rgba = 0x00FF0080; c[0].filled = 1; c[0].width = c[0].height = 40;
        c[1].kind = DrawingKind::Circle; c[1].rgba = 0x00FFFFFF; c[1].filled = 1; c[1].x = 76; c[1].y = 22; c[1].radius = 8;
        c[2].kind = DrawingKind::Line; c[2].rgba = 0xFF0000FF; c[2].y = c[2].y2 = 80; c[2].x2 = 100; c[2].thickness = 4;
        c[3].kind = DrawingKind::Text; c[3].rgba = 0xFFFFFFFF; c[3].x = 48; c[3].y = 48; c[3].textLength = 5;
        wcscpy_s(c[3].text, L"NPC \u03A9");
        InterlockedExchange64(&drawing->expires, GetTickCount64() + 2000);
        InterlockedIncrement(&drawing->sequence);
    }
    void WaitForDrawing(IDXGISwapChain* swap, LONG backend) const {
        const auto end = GetTickCount64() + 1850;
        LONG state = 0;
        do {
            Hr(swap->Present(0, 0), "present while waiting for script raster");
            state = InterlockedCompareExchange(&drawing->status, 0, 0);
            if (state == backend) return;
            Sleep(4);
        } while (state >= 0 && GetTickCount64() < end);
        throw std::runtime_error("Script drawing was not presented, status " + std::to_string(state));
    }
};
using StartFn = DWORD (WINAPI*)(const wchar_t*);
void Start(StartFn start, Mapping& mapping)
{
    DWORD result = start(mapping.name.c_str());
    if (result) throw std::runtime_error("Start failed with " + std::to_string(result));
    mapping.Show();
}
DXGI_SWAP_CHAIN_DESC1 Desc(DXGI_FORMAT format, DXGI_SWAP_EFFECT effect)
{
    DXGI_SWAP_CHAIN_DESC1 d{};
    d.Width = 128; d.Height = 104; d.Format = format; d.SampleDesc.Count = 1;
    d.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT; d.BufferCount = 2; d.SwapEffect = effect;
    return d;
}
struct Sample { UINT x, y; DWORD rgb; };
void VerifyDrawing(const BYTE* bits, UINT pitch, UINT width, UINT height, bool rgba, bool menu, const char* label) {
    auto color = [&](UINT x, UINT y) {
        const BYTE* p = bits + y * pitch + x * 4;
        return static_cast<DWORD>(rgba ? RGB(p[2], p[1], p[0]) : RGB(p[0], p[1], p[2]));
    };
    const DWORD blend = color(2, 3);
    if (menu) Check(blend == 0xc74218, "The opaque menu must cover the drawing where the layers overlap.");
    else Check(blend == 0x00807f || blend == 0x00807e || blend == 0x008080, "Half-alpha green must blend over the blue game frame.");
    Check(color(width * 48 / 100, height / 10) == 0x0000ff, "Unpainted game pixels must stay blue.");
    Check(color(width * 76 / 100, height * 22 / 100) == 0x00ffff, "Scaled circle center must be cyan.");
    Check(color(width / 2, height * 80 / 100) == 0xff0000, "Scaled line center must be red.");
    unsigned glyphPixels = 0;
    for (UINT y = height * 48 / 100; y < height * 75 / 100; ++y)
        for (UINT x = width * 48 / 100; x < width; ++x) if ((color(x, y) & 0xFF0000) > 0x400000) ++glyphPixels;
    Check(glyphPixels > 10, "DirectWrite text must generate visible glyphs.");
    std::printf("PASS %s\n", label);
}
void VerifyPixels(const BYTE* data, UINT pitch, bool visible, DWORD expected, const char* label, UINT outsideX = 36, const Sample* extra = nullptr)
{
    DWORD sample[2];
    std::memcpy(&sample[0], data + pitch * 3 + 2 * 4, 4);
    std::memcpy(&sample[1], data + pitch * 3 + outsideX * 4, 4);
    // Only RGB is meaningful for a windowed swap chain with ignored alpha.
    if ((sample[0] & 0xffffff) != (visible ? expected : 0) || (sample[1] & 0xffffff) != 0) {
        char message[224];
        sprintf_s(message, "%s: menu RGB %06lX, outside %06lX, expected %06lX and 0", label,
            sample[0] & 0xffffff, sample[1] & 0xffffff, visible ? expected : 0);
        throw std::runtime_error(message);
    }
    if (extra) {
        DWORD corner{};
        std::memcpy(&corner, data + pitch * extra->y + 4 * extra->x, 4);
        if ((corner & 0xffffff) != extra->rgb) throw std::runtime_error(std::string(label) + ": bottom-right content missing");
    }
    std::printf("PASS %s\n", label);
}

void Check11(IDXGISwapChain1* swap, ID3D11Device* device, ID3D11DeviceContext* context,
    bool visible, DWORD expected, const char* label, bool usePresent1 = false, Mapping* map = nullptr,
    UINT outsideX = 36, const Sample* extra = nullptr, bool verifyDrawing = false)
{
    ComPtr<ID3D11Texture2D> back, staging;
    ComPtr<ID3D11RenderTargetView> rtv;
    Hr(swap->GetBuffer(0, IID_PPV_ARGS(&back)), "DX11 GetBuffer");
    Hr(device->CreateRenderTargetView(back.Get(), nullptr, &rtv), "DX11 RTV");
    const float black[4] = {0,0,verifyDrawing ? 1.f : 0.f,1};
    context->ClearRenderTargetView(rtv.Get(), black);
    DXGI_PRESENT_PARAMETERS parameters{};
    HRESULT present = usePresent1 ? swap->Present1(0, 0, &parameters) : swap->Present(0, 0);
    Hr(present, "DX11 Present");
    if (map && !map->Status()) std::printf("DX11 status %ld, Present 0x%08lX, foreground %p, expected %p\n",
        map->Status(), present, GetForegroundWindow(), reinterpret_cast<HWND>(map->view->window));
    D3D11_TEXTURE2D_DESC desc{};
    back->GetDesc(&desc);
    desc.Usage = D3D11_USAGE_STAGING; desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ; desc.BindFlags = desc.MiscFlags = 0;
    Hr(device->CreateTexture2D(&desc, nullptr, &staging), "DX11 staging texture");
    context->CopyResource(staging.Get(), back.Get());
    D3D11_MAPPED_SUBRESOURCE mapped{};
    Hr(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped), "DX11 GPU readback");
    if (verifyDrawing) VerifyDrawing(static_cast<const BYTE*>(mapped.pData), mapped.RowPitch, desc.Width, desc.Height, false, visible, label);
    else VerifyPixels(static_cast<const BYTE*>(mapped.pData), mapped.RowPitch, visible, expected, label, outsideX, extra);
    context->Unmap(staging.Get(), 0);
}

void Test11(IDXGIFactory4* factory, IDXGIAdapter* adapter, StartFn start, UINT deviceFlags)
{
    Window window, other;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    Hr(D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, nullptr, deviceFlags, nullptr, 0, D3D11_SDK_VERSION,
        &device, nullptr, &context), "DX11 WARP device");
    auto desc = Desc(DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SWAP_EFFECT_SEQUENTIAL);
    desc.BufferCount = 1;
    ComPtr<IDXGISwapChain1> swap, otherSwap;
    Hr(factory->CreateSwapChainForHwnd(device.Get(), window.handle, &desc, nullptr, nullptr, &swap), "DX11 swap chain");
    Hr(factory->CreateSwapChainForHwnd(device.Get(), other.handle, &desc, nullptr, nullptr, &otherSwap), "other window swap chain");
    Mapping map(window.handle, 11 + deviceFlags);
    window.Focus();
    Start(start, map);
    Check11(swap.Get(), device.Get(), context.Get(), true, 0xc74218, "DX11 existing swap chain contains menu pixels", false, &map);
    Check(map.Status() == 11 && map.view->lastDrawn, "DX11 did not confirm the real Present.");
    Check11(otherSwap.Get(), device.Get(), context.Get(), false, 0, "second HWND stays untouched");
    map.Hide();
    Check11(swap.Get(), device.Get(), context.Get(), false, 0, "hidden DX11 menu leaves the next frame intact");
    map.PublishDrawing();
    map.WaitForDrawing(swap.Get(), 11);
    context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_LINELIST);
    Check11(swap.Get(), device.Get(), context.Get(), false, 0, "DX11 script-only alpha, empty pixels, line, circle and text", false, nullptr, 36, nullptr, true);
    D3D11_PRIMITIVE_TOPOLOGY restored{};
    context->IAGetPrimitiveTopology(&restored);
    Check(restored == D3D11_PRIMITIVE_TOPOLOGY_LINELIST, "Overlay leaked its pipeline topology into the game.");
    map.Show();
    Check11(swap.Get(), device.Get(), context.Get(), true, 0xc74218, "DX11 opaque menu above transparent script", true, nullptr, 36, nullptr, true);
    InterlockedIncrement(&map.drawing->sequence);
    map.drawing->count = 0; map.drawing->runEpoch = 2;
    InterlockedIncrement(&map.drawing->sequence);
    Check11(swap.Get(), device.Get(), context.Get(), true, 0xc74218, "clearing the script keeps the menu and removes script pixels");
    map.Hide();
    map.PublishDrawing();
    InterlockedExchange64(&map.drawing->expires, GetTickCount64() - 1);
    Check11(swap.Get(), device.Get(), context.Get(), false, 0, "expired script is absent from the game frame");
    Hr(swap->ResizeBuffers(1, 84, 52, DXGI_FORMAT_UNKNOWN, 0), "DX11 resize after rendering");
    map.Pixels(0x4357a1); map.Show();
    Check11(swap.Get(), device.Get(), context.Get(), true, 0x4357a1, "DX11 Present1 after resize uses the new frame", true);
    map.Pixels(0x4357a1, 48, 96, 0x36b57a); map.Show();
    Hr(swap->ResizeBuffers(1, 64, 32, DXGI_FORMAT_UNKNOWN, 0), "DX11 downsize");
    const Sample scaledCorner{14, 28, 0x36b57a};
    Check11(swap.Get(), device.Get(), context.Get(), true, 0x4357a1, "small back buffer fits the menu footer", false, nullptr, 36, &scaledCorner);
    Hr(swap->ResizeBuffers(1, 88, 100, DXGI_FORMAT_UNKNOWN, 0), "DX11 restore size");
    const Sample large{44, 88, 0x36b57a};
    Check11(swap.Get(), device.Get(), context.Get(), true, 0x4357a1, "restored back buffer uses the same frame at full size", false, nullptr, 70, &large);
}

void Test9(StartFn start, bool extended, DWORD vertexFlags = D3DCREATE_SOFTWARE_VERTEXPROCESSING) {
    Window window;
    ComPtr<IDirect3D9> factory;
    ComPtr<IDirect3D9Ex> factoryEx;
    if (extended) { Hr(Direct3DCreate9Ex(D3D_SDK_VERSION, &factoryEx), "DX9Ex factory"); factory = factoryEx; }
    else factory.Attach(Direct3DCreate9(D3D_SDK_VERSION));
    Check(factory != nullptr, "DX9 factory");
    D3DPRESENT_PARAMETERS parameters{};
    parameters.BackBufferWidth = 128; parameters.BackBufferHeight = 104; parameters.BackBufferFormat = D3DFMT_X8R8G8B8;
    parameters.BackBufferCount = 1; parameters.Windowed = TRUE; parameters.hDeviceWindow = window.handle;
    parameters.SwapEffect = D3DSWAPEFFECT_COPY; parameters.PresentationInterval = D3DPRESENT_INTERVAL_IMMEDIATE;
    ComPtr<IDirect3DDevice9> device;
    ComPtr<IDirect3DDevice9Ex> deviceEx;
    const DWORD flags = vertexFlags | D3DCREATE_NOWINDOWCHANGES;
    if (extended) {
        Hr(factoryEx->CreateDeviceEx(0, D3DDEVTYPE_HAL, window.handle, flags, &parameters, nullptr, &deviceEx), "DX9Ex device");
        device = deviceEx;
    } else Hr(factory->CreateDevice(0, D3DDEVTYPE_HAL, window.handle, flags, &parameters, &device), "DX9 device");
    Mapping map(window.handle, extended ? 99 : 9);
    window.Focus(); Start(start, map);
    const auto present = [&](bool swapPresent = false) {
        if (swapPresent) {
            ComPtr<IDirect3DSwapChain9> swap;
            Hr(device->GetSwapChain(0, &swap), "DX9 GetSwapChain");
            Hr(swap->Present(nullptr, nullptr, nullptr, nullptr, 0), "DX9 swap Present");
        } else if (deviceEx) Hr(deviceEx->PresentEx(nullptr, nullptr, nullptr, nullptr, 0), "DX9 PresentEx");
        else Hr(device->Present(nullptr, nullptr, nullptr, nullptr), "DX9 Present");
    };
    const auto checkFrame = [&](bool menu, bool drawing, const char* label, bool swapPresent = false) {
        Hr(device->Clear(0, nullptr, D3DCLEAR_TARGET, drawing ? 0xff0000ff : 0xff000000, 1, 0), "DX9 clear");
        // A non-default state must survive both fixed-function compositing and script painting.
        Hr(device->SetRenderState(D3DRS_FOGENABLE, TRUE), "DX9 set game fog");
        Hr(device->SetSamplerState(0, D3DSAMP_ADDRESSU, D3DTADDRESS_WRAP), "DX9 set game sampler");
        present(swapPresent);
        if (menu && map.Status() != 9) std::printf("DX9 receipt %ld\n", map.Status());
        DWORD fog{}, sampler{};
        Hr(device->GetRenderState(D3DRS_FOGENABLE, &fog), "DX9 restore game fog");
        Hr(device->GetSamplerState(0, D3DSAMP_ADDRESSU, &sampler), "DX9 restore game sampler");
        Check(fog == TRUE && sampler == D3DTADDRESS_WRAP, "DX9 leaked overlay state into game");
        ComPtr<IDirect3DSurface9> buffer, staging;
        Hr(device->GetBackBuffer(0, 0, D3DBACKBUFFER_TYPE_MONO, &buffer), "DX9 read backbuffer");
        D3DSURFACE_DESC desc{}; Hr(buffer->GetDesc(&desc), "DX9 surface dimensions");
        Hr(device->CreateOffscreenPlainSurface(desc.Width, desc.Height, desc.Format, D3DPOOL_SYSTEMMEM, &staging, nullptr), "DX9 staging");
        Hr(device->GetRenderTargetData(buffer.Get(), staging.Get()), "DX9 GPU readback");
        D3DLOCKED_RECT pixels{}; Hr(staging->LockRect(&pixels, nullptr, D3DLOCK_READONLY), "DX9 map readback");
        if (drawing) VerifyDrawing(static_cast<const BYTE*>(pixels.pBits), pixels.Pitch, desc.Width, desc.Height, false, menu, label);
        else VerifyPixels(static_cast<const BYTE*>(pixels.pBits), pixels.Pitch, menu, 0xc74218, label);
        Hr(staging->UnlockRect(), "DX9 unmap readback");
    };
    checkFrame(true, false, extended ? "DX9Ex existing device menu with preserved state" : "DX9 existing device menu with preserved state");
    Check(map.Status() == 9 && map.view->lastDrawn, "DX9 did not confirm successful presentation");
    checkFrame(true, false, "DX9 direct swap-chain presentation", true);
    {
        ComPtr<IDirect3DSurface9> original, alternate, restored, unsupported;
        Hr(device->GetRenderTarget(0, &original), "DX9 original target");
        Hr(device->CreateRenderTarget(32, 32, D3DFMT_X8R8G8B8, D3DMULTISAMPLE_NONE, 0, FALSE, &alternate, nullptr), "DX9 game offscreen target");
        Hr(device->SetRenderTarget(0, alternate.Get()), "DX9 set game offscreen target");
        const D3DVIEWPORT9 viewport{2, 3, 16, 17, .2f, .8f};
        Hr(device->SetViewport(&viewport), "DX9 game viewport");
        present();
        D3DVIEWPORT9 after{};
        Hr(device->GetRenderTarget(0, &restored), "DX9 restore game offscreen target");
        Hr(device->GetViewport(&after), "DX9 restore game viewport");
        Check(restored.Get() == alternate.Get() && after.X == 2 && after.Y == 3 && after.Width == 16 && after.Height == 17 &&
            after.MinZ == .2f && after.MaxZ == .8f, "DX9 changed offscreen render target or viewport");
        Hr(device->CreateRenderTarget(32, 32, D3DFMT_R5G6B5, D3DMULTISAMPLE_NONE, 0, FALSE, &unsupported, nullptr), "DX9 unsupported target fixture");
        const BYTE pixel[]{0, 0, 255, 255};
        const MenuFrame frame{1, 1, 1, 1, pixel};
        OverlayLayers layers{&frame};
        Check(DrawD3D9Menu(device.Get(), unsupported.Get(), layers) == -1 && !layers.menuResult, "DX9 unsupported target must fail without a paint receipt");
        Hr(device->SetRenderTarget(0, original.Get()), "DX9 restore fixture target");
        std::puts("PASS DX9 restores offscreen target and viewport; unsupported format has no paint receipt");
    }
    {
        Hr(device->Clear(0, nullptr, D3DCLEAR_TARGET, 0xff000000, 1, 0), "DX9 clear before partial presentation");
        InterlockedExchange(&map.view->status, 0);
        const RECT full{0, 0, 128, 104};
        Hr(device->Present(&full, nullptr, nullptr, nullptr), "DX9 source rectangle presentation");
        Check(map.Status() == 0, "DX9 partial presentation must not report painted overlay");
        std::puts("PASS DX9 partial presentation leaves the overlay to desktop fallback");
    }
    map.Hide(); map.PublishDrawing();
    const auto end = GetTickCount64() + 1850;
    while (InterlockedCompareExchange(&map.drawing->status, 0, 0) != 9 && GetTickCount64() < end) { present(); Sleep(4); }
    checkFrame(false, true, "DX9 script alpha, untouched pixels, line, circle and text");
    {
        Hr(device->Clear(0, nullptr, D3DCLEAR_TARGET, 0xff000000, 1, 0), "DX9 clear before nonblocking presentation");
        InterlockedExchange(&map.drawing->status, 0);
        ComPtr<IDirect3DSwapChain9> swap;
        Hr(device->GetSwapChain(0, &swap), "DX9 nonblocking swap");
        for (int attempt = 0; attempt < 8; ++attempt) {
            const auto result = deviceEx ? deviceEx->PresentEx(nullptr, nullptr, nullptr, nullptr, D3DPRESENT_DONOTWAIT)
                : swap->Present(nullptr, nullptr, nullptr, nullptr, D3DPRESENT_DONOTWAIT);
            Check(SUCCEEDED(result) || result == D3DERR_WASSTILLDRAWING, "DX9 nonblocking fixture presentation");
        }
        Check(InterlockedCompareExchange(&map.drawing->status, 0, 0) == 0, "DX9 nonblocking drawing must not publish a receipt");
        ComPtr<IDirect3DSurface9> buffer, staging;
        Hr(device->GetBackBuffer(0, 0, D3DBACKBUFFER_TYPE_MONO, &buffer), "DX9 nonblocking backbuffer");
        Hr(device->CreateOffscreenPlainSurface(128, 104, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM, &staging, nullptr), "DX9 nonblocking readback surface");
        Hr(device->GetRenderTargetData(buffer.Get(), staging.Get()), "DX9 nonblocking readback");
        D3DLOCKED_RECT pixels{}; Hr(staging->LockRect(&pixels, nullptr, D3DLOCK_READONLY), "DX9 nonblocking map");
        VerifyPixels(static_cast<const BYTE*>(pixels.pBits), pixels.Pitch, false, 0,
            "DX9 nonblocking retries do not repeatedly blend script pixels or claim presentation");
        Hr(staging->UnlockRect(), "DX9 nonblocking unmap");
    }
    map.Show(); checkFrame(true, true, "DX9 menu over script drawing");
    InterlockedExchange64(&map.drawing->expires, GetTickCount64() - 1); map.Hide();
    checkFrame(false, false, "DX9 expired drawing and hidden menu leave game intact");
    // No default-pool or back-buffer references may survive presentation.
    parameters.BackBufferWidth = 96; parameters.BackBufferHeight = 80;
    if (deviceEx) Hr(deviceEx->ResetEx(&parameters, nullptr), "DX9 ResetEx after drawing");
    else Hr(device->Reset(&parameters), "DX9 Reset after drawing");
    map.Show(); checkFrame(true, false, "DX9 redraws after device reset");
    InterlockedExchange(&map.view->renderer, 11);
    checkFrame(false, false, "DX9 obeys explicit renderer selection");
    InterlockedExchange64(&map.view->heartbeat, 0); Sleep(350);
    checkFrame(false, false, "DX9 detach restores hooks and leaves game intact");
}

D3D12_RESOURCE_BARRIER Barrier(ID3D12Resource* resource, D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after)
{
    D3D12_RESOURCE_BARRIER b{};
    b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    b.Transition.pResource = resource; b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    b.Transition.StateBefore = before; b.Transition.StateAfter = after;
    return b;
}
struct Game12 {
    ComPtr<ID3D12Device> device;
    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<ID3D12Fence> fence;
    UINT64 serial = 0;
    ComPtr<ID3D12CommandAllocator> allocator;
    ComPtr<ID3D12GraphicsCommandList> commands;
    ComPtr<ID3D12DescriptorHeap> rtv;
    explicit Game12(IDXGIAdapter* adapter)
    {
        Hr(D3D12CreateDevice(adapter, D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device)), "DX12 WARP device");
        D3D12_COMMAND_QUEUE_DESC q{};
        Hr(device->CreateCommandQueue(&q, IID_PPV_ARGS(&queue)), "DX12 direct queue");
        Hr(device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence)), "DX12 fence");
        Hr(device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&allocator)), "DX12 allocator");
        Hr(device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocator.Get(), nullptr, IID_PPV_ARGS(&commands)), "DX12 list");
        Hr(commands->Close(), "DX12 initial close");
        D3D12_DESCRIPTOR_HEAP_DESC h{}; h.Type = D3D12_DESCRIPTOR_HEAP_TYPE_RTV; h.NumDescriptors = 1;
        Hr(device->CreateDescriptorHeap(&h, IID_PPV_ARGS(&rtv)), "DX12 descriptor heap");
    }
    void Begin()
    {
        Hr(allocator->Reset(), "DX12 allocator reset"); Hr(commands->Reset(allocator.Get(), nullptr), "DX12 list reset");
    }
    void Finish()
    {
        Hr(commands->Close(), "DX12 list close");
        ID3D12CommandList* lists[] = { commands.Get() };
        queue->ExecuteCommandLists(1, lists);
        Hr(queue->Signal(fence.Get(), ++serial), "DX12 queue signal");
        ULONGLONG deadline = GetTickCount64() + 5000;
        while (fence->GetCompletedValue() < serial && GetTickCount64() < deadline) Sleep(1);
        Hr(device->GetDeviceRemovedReason(), "DX12 device health"); Check(fence->GetCompletedValue() >= serial, "DX12 GPU timed out");
    }
    void CheckFrame(IDXGISwapChain3* swap, Mapping& map, bool expectMenu, LONG expectedStatus, const char* label,
        bool verifyDrawing = false, OverlayLayers* direct = nullptr, IDXGISwapChain* presentingChain = nullptr)
    {
        UINT index = swap->GetCurrentBackBufferIndex();
        ComPtr<ID3D12Resource> back;
        Hr(swap->GetBuffer(index, IID_PPV_ARGS(&back)), "DX12 current back buffer");
        Begin();
        auto b = Barrier(back.Get(), D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_RENDER_TARGET); commands->ResourceBarrier(1, &b);
        const auto handle = rtv->GetCPUDescriptorHandleForHeapStart();
        device->CreateRenderTargetView(back.Get(), nullptr, handle);
        const float black[4] = {0,0,verifyDrawing ? 1.f : 0.f,1}; commands->ClearRenderTargetView(handle, black, 0, nullptr);
        b = Barrier(back.Get(), D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_PRESENT); commands->ResourceBarrier(1, &b);
        Finish();
        if (direct) {
            Check(DrawD3D12Menu(swap, *direct, presentingChain) == 12, "The pre-existing WOA swap chain did not acquire its own queue.");
            Check((!direct->menu || direct->menuResult > 0) && (!direct->script || direct->scriptResult > 0), "Missing internal layer.");
        } else {
            Hr(swap->Present(0, 0), "DX12 menu Present");
            if (expectedStatus && map.Status() != expectedStatus) throw std::runtime_error(std::string(label) + " unexpected status " + std::to_string(map.Status()));
            // The flip-sequential chain retains this buffer's pixels. Present the
            // other buffer while hidden, then legally read the current buffer.
            map.Hide();
            for (UINT i = 0; i < 2 && swap->GetCurrentBackBufferIndex() != index; ++i) Hr(swap->Present(0, 0), "DX12 rotate");
            Check(swap->GetCurrentBackBufferIndex() == index, "DX12 buffer did not rotate.");
        }
        auto desc = back->GetDesc();
        D3D12_PLACED_SUBRESOURCE_FOOTPRINT placed{}; UINT64 total = 0;
        device->GetCopyableFootprints(&desc, 0, 1, 0, &placed, nullptr, nullptr, &total);
        D3D12_HEAP_PROPERTIES heap{}; heap.Type = D3D12_HEAP_TYPE_READBACK;
        D3D12_RESOURCE_DESC rb{}; rb.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER; rb.Width = total; rb.Height = 1;
        rb.MipLevels = rb.DepthOrArraySize = 1; rb.SampleDesc.Count = 1; rb.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        ComPtr<ID3D12Resource> readback;
        Hr(device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &rb, D3D12_RESOURCE_STATE_COPY_DEST, nullptr,
            IID_PPV_ARGS(&readback)), "DX12 readback buffer");
        D3D12_TEXTURE_COPY_LOCATION dst{}, src{};
        dst.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT; dst.pResource = readback.Get(); dst.PlacedFootprint = placed;
        src.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX; src.pResource = back.Get();
        Begin();
        b = Barrier(back.Get(), D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_COPY_SOURCE); commands->ResourceBarrier(1, &b);
        commands->CopyTextureRegion(&dst, 0, 0, 0, &src, nullptr);
        b = Barrier(back.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_PRESENT); commands->ResourceBarrier(1, &b);
        Finish();
        void* bits{};
        Hr(readback->Map(0, nullptr, &bits), "DX12 GPU readback");
        if (verifyDrawing)
            VerifyDrawing(static_cast<const BYTE*>(bits), placed.Footprint.RowPitch, static_cast<UINT>(desc.Width), desc.Height, true, expectMenu, label);
        else VerifyPixels(static_cast<const BYTE*>(bits), placed.Footprint.RowPitch, expectMenu, 0x1842c7, label);
        readback->Unmap(0, nullptr);
    }
};

void TestGlacierMemory(IDXGIFactory4* factory, IDXGIAdapter* adapter) {
    Game12 game(adapter);
    auto desc = Desc(DXGI_FORMAT_R8G8B8A8_UNORM, DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL);
    ComPtr<IDXGISwapChain1> created; ComPtr<IDXGISwapChain3> chain;
    Hr(factory->CreateSwapChainForComposition(game.queue.Get(), &desc, nullptr, &created), "windowless WOA chain");
    Hr(created.As(&chain), "WOA swap chain3");
    Mapping map(nullptr, 78); map.PublishDrawing();
    const MenuFrame menu{map.view->width, map.view->height, map.view->sequence, 1, reinterpret_cast<BYTE*>(map.view + 1)};
    DrawingFrameView frame{100, 100, map.drawing->count, map.drawing->sequence, 1,
        reinterpret_cast<DrawingCommand*>(map.drawing + 1), map.drawing->expires, map.drawing, 1};
    const auto deadline = GetTickCount64() + 1500;
    while (!LatestDrawingRaster(frame, desc.Width, desc.Height) && GetTickCount64() < deadline) Sleep(2);
    std::vector<BYTE> device(0x30fa850);
    void* wrapper[]{nullptr, factory, chain.Get()};
    uintptr_t slot = reinterpret_cast<uintptr_t>(device.data());
    auto* wrapperPointer = wrapper;
    auto* queue = game.queue.Get();
    memcpy(device.data() + 0x10aa8, &wrapperPointer, sizeof(wrapperPointer));
    memcpy(device.data() + 0x30fa848, &queue, sizeof(queue));
    // Start observing only AFTER CreateSwapChain (as when attaching mid-mission).
    Check(InstallD3D12MenuHooks(factory), "DX12 hooks");
    EnableMenuPresents(true);
    const auto table = *reinterpret_cast<void***>(chain.Get());
    auto before = table[8];
    OverlayLayers layers{&menu, &frame};
    Check(DrawD3D12Menu(chain.Get(), layers) == -2, "Unqualified WOA layout must not provide a queue.");
    SetGlacierDeviceSlot(reinterpret_cast<uintptr_t>(&slot));
    Check(ObserveGlacierPresentation() && before != table[8], "Observe the existing chain's Present without calling its COM methods asynchronously.");
    game.CheckFrame(chain.Get(), map, true, 0, "windowless WOA internal menu over ESP", true, &layers);
    layers.menu = nullptr;
    game.CheckFrame(chain.Get(), map, false, 0, "windowless WOA ESP with the menu closed", true, &layers);
    UINT nodes[]{1, 1};
    IUnknown* queues[]{game.queue.Get(), game.queue.Get()};
    Hr(chain->ResizeBuffers1(2, desc.Width, desc.Height, desc.Format, 0, nodes, queues), "WOA same-queue display reset");
    DeactivateD3D12MenuHooks();
    Check(InstallD3D12MenuHooks(factory), "reattach WOA DX12");
    game.CheckFrame(chain.Get(), map, false, 0, "WOA queue recovery after display reset and reattach", true, &layers);
    DeactivateD3D12MenuHooks(); EnableMenuPresents(false); SetGlacierDeviceSlot(0); ResetD3D11Menu();
    Check(table[8] == before, "WOA Present hook was not restored.");

    // Match the stock game's public Streamline overlay contract without
    // loading the vendor's implementation or touching any desktop window.
    wchar_t executable[MAX_PATH]{};
    Check(GetModuleFileNameW(nullptr, executable, MAX_PATH) != 0, "Fixture executable path");
    const std::wstring path(executable);
    const auto fixturePath = path.substr(0, path.find_last_of(L"\\/") + 1) + L"fixtures\\sl.interposer.dll";
    const auto proxyModule = LoadLibraryW(fixturePath.c_str());
    Check(proxyModule != nullptr, "Owned Streamline contract fixture");
    const auto createProxy = reinterpret_cast<IUnknown*(*)(IDXGISwapChain3*)>(GetProcAddress(proxyModule, "MenuProxyFixtureCreate"));
    const auto queries = reinterpret_cast<ULONG(*)()>(GetProcAddress(proxyModule, "MenuProxyFixtureQueries"));
    Check(createProxy && queries, "Owned proxy fixture exports");
    ComPtr<IUnknown> proxyOwner;
    proxyOwner.Attach(createProxy(chain.Get()));
    Check(proxyOwner != nullptr, "Owned swap-chain proxy");
    ComPtr<IDXGISwapChain1> proxy;
    Hr(proxyOwner.As(&proxy), "Proxy swap-chain interface");
    auto* proxyTable = *reinterpret_cast<void***>(proxy.Get());
    const auto proxyBefore = proxyTable[8], proxyBefore1 = proxyTable[22];
    Check(StreamlinePresentation::PresentTable(proxyTable), "Documented Streamline image must be recognized");
    ComPtr<IDXGISwapChain> native;
    Check(StreamlinePresentation::Resolve(proxy.Get(), native) && native.Get() == chain.Get(),
        "Official native-interface query must retain the actual DXGI chain");
    native.Reset();
    std::array<void*, 40> privateTable{};
    memcpy(privateTable.data(), proxyTable, sizeof(privateTable));
    struct { void** table; } unknown{privateTable.data()};
    Check(!StreamlinePresentation::PresentTable(privateTable.data()) &&
        !StreamlinePresentation::Resolve(reinterpret_cast<IDXGISwapChain*>(&unknown), native),
        "Private vtables must not be treated as DXGI or Streamline proxies");

    wrapper[2] = proxy.Get();
    SetGlacierDeviceSlot(reinterpret_cast<uintptr_t>(&slot));
    Check(InstallD3D12MenuHooks(factory), "Proxy DX12 hooks");
    EnableMenuPresents(true);
    const auto queriesBeforeObserve = queries();
    Check(ObserveGlacierPresentation() && proxyTable[8] != proxyBefore && proxyTable[22] != proxyBefore1,
        "The observed Streamline image must install both Present callbacks");
    Check(queries() == queriesBeforeObserve, "The asynchronous watchdog must not call proxy COM methods");
    Hr(proxy->Present(0, 0), "Proxy Present callback");
    DXGI_PRESENT_PARAMETERS fullFrame{};
    Hr(proxy->Present1(0, 0, &fullFrame), "Proxy Present1 callback");
    Check(queries() == queriesBeforeObserve + 2, "Each genuine proxy callback must resolve the documented native interface once");
    map.PublishDrawing();
    frame = {100, 100, map.drawing->count, map.drawing->sequence, 1,
        reinterpret_cast<DrawingCommand*>(map.drawing + 1), map.drawing->expires, map.drawing, 1};
    const auto proxyRasterDeadline = GetTickCount64() + 1500;
    while (!LatestDrawingRaster(frame, desc.Width, desc.Height) && GetTickCount64() < proxyRasterDeadline) Sleep(2);
    layers = {&menu, &frame};
    Check(DrawD3D12Menu(chain.Get(), layers, chain.Get()) == -2,
        "An inner chain alone must not match the authoritative exposed proxy");
    game.CheckFrame(chain.Get(), map, true, 0, "Streamline native chain and exact proxy queue render menu over ESP", true, &layers, proxy.Get());
    layers.menu = nullptr;
    game.CheckFrame(chain.Get(), map, false, 0, "Streamline ESP pixels remain when the menu is closed", true, &layers, proxy.Get());
    DeactivateD3D12MenuHooks(); EnableMenuPresents(false); SetGlacierDeviceSlot(0); ResetD3D11Menu();
    Check(proxyTable[8] == proxyBefore && proxyTable[22] == proxyBefore1,
        "Detach must restore both original proxy Present functions");
    proxy.Reset(); proxyOwner.Reset();
    FreeLibrary(proxyModule);
    std::puts("PASS Streamline official interface, callback identity, no asynchronous COM, unknown-wrapper refusal and detach");
}

void Test12(IDXGIFactory4* factory, IDXGIAdapter* adapter, StartFn start)
{
    Window window;
    Game12 game(adapter);
    auto desc = Desc(DXGI_FORMAT_R8G8B8A8_UNORM, DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL);
    const auto makeSwap = [&] {
        ComPtr<IDXGISwapChain1> first; ComPtr<IDXGISwapChain3> swap;
        Hr(factory->CreateSwapChainForHwnd(game.queue.Get(), window.handle, &desc, nullptr, nullptr, &first), "DX12 swap chain");
        Hr(first.As(&swap), "DX12 swap chain interface"); return swap;
    };
    auto swap = makeSwap();
    Mapping map(window.handle, 12);
    window.Focus(); Start(start, map);
    game.CheckFrame(swap.Get(), map, false, -2, "existing DX12 swap chain without its queue stays intact");
    IUnknown* queues[] = { game.queue.Get(), game.queue.Get() }; UINT nodes[] = { 1, 1 };
    Hr(swap->ResizeBuffers1(0, 96, 80, DXGI_FORMAT_UNKNOWN, 0, nodes, queues), "DX12 ResizeBuffers1 (retain buffer count)");
    map.Show();
    game.CheckFrame(swap.Get(), map, true, 12, "DX12 uses the exact queue supplied to zero-count ResizeBuffers1");
    map.PublishDrawing();
    map.WaitForDrawing(swap.Get(), 12);
    game.CheckFrame(swap.Get(), map, false, 0, "DX12 script-only alpha, empty pixels, line, circle and text", true);
    map.Show();
    game.CheckFrame(swap.Get(), map, true, 12, "DX12 opaque menu and transparent script share one back buffer", true);
    InterlockedExchange64(&map.drawing->expires, 0);
    Hr(swap->ResizeBuffers(2, 84, 52, DXGI_FORMAT_UNKNOWN, 0), "DX12 regular resize after drawing");
    map.Show();
    game.CheckFrame(swap.Get(), map, true, 12, "DX12 redraws after a regular resize");
    game.CheckFrame(swap.Get(), map, false, 0, "hidden DX12 menu leaves the next frame intact");
    swap.Reset();
    swap = makeSwap(); map.Show();
    game.CheckFrame(swap.Get(), map, true, 12, "DX12 newly created swap chain contains menu pixels");
    map.Show(); InterlockedExchange64(&map.view->heartbeat, 0);
    Sleep(350);
    game.CheckFrame(swap.Get(), map, false, 0, "closed session releases the DX12 swap chain");
    ComPtr<ID3D12InfoQueue> info;
    if (SUCCEEDED(game.device.As(&info))) {
        for (UINT64 i = 0; i < info->GetNumStoredMessagesAllowedByRetrievalFilter(); ++i) {
            SIZE_T length = 0; Hr(info->GetMessage(i, nullptr, &length), "DX12 debug message length");
            std::vector<BYTE> bytes(length);
            auto* message = reinterpret_cast<D3D12_MESSAGE*>(bytes.data());
            Hr(info->GetMessage(i, message, &length), "DX12 debug message");
            if (message->Severity == D3D12_MESSAGE_SEVERITY_CORRUPTION || message->Severity == D3D12_MESSAGE_SEVERITY_ERROR)
                throw std::runtime_error(message->pDescription);
        }
        std::puts("PASS DX12 debug layer reported no resource-state or queue errors");
    }
}
} // namespace

int wmain(int argc, wchar_t** argv)
{
    try {
        Check(argc == 2, "Usage: MenuFixture.exe <runtime DLL | --background | --opengl-memory | --glacier-memory>");
        if (wcscmp(argv[1], L"--opengl-memory") == 0) { TestOpenGLMemory(); return 0; }
        if (wcscmp(argv[1], L"--glacier-memory") == 0) {
            ComPtr<IDXGIFactory4> factory; ComPtr<IDXGIAdapter> warp;
            Hr(CreateDXGIFactory1(IID_PPV_ARGS(&factory)), "DXGI factory");
            Hr(factory->EnumWarpAdapter(IID_PPV_ARGS(&warp)), "WARP adapter");
            TestGlacierMemory(factory.Get(), warp.Get()); return 0;
        }
        backgroundOnly = wcscmp(argv[1], L"--background") == 0;
        StartFn start = &::Start;
        if (!backgroundOnly) {
            HMODULE runtime = LoadLibraryW(argv[1]);
            Check(runtime != nullptr, "Could not load production menu runtime.");
            start = reinterpret_cast<StartFn>(static_cast<void*>(GetProcAddress(runtime, "Start")));
        }
        Check(start != nullptr, "Start export missing.");
        ComPtr<ID3D12Debug> debug;
        if (SUCCEEDED(D3D12GetDebugInterface(IID_PPV_ARGS(&debug)))) debug->EnableDebugLayer();
        ComPtr<IDXGIFactory4> factory; ComPtr<IDXGIAdapter> warp;
        Hr(CreateDXGIFactory1(IID_PPV_ARGS(&factory)), "DXGI factory");
        Hr(factory->EnumWarpAdapter(IID_PPV_ARGS(&warp)), "WARP adapter");
        Test9(start, false);
        Test9(start, true);
        std::puts("D3D9 multithreaded hardware vertex processing");
        Test9(start, false, D3DCREATE_HARDWARE_VERTEXPROCESSING | D3DCREATE_MULTITHREADED);
        std::puts("D3D9Ex multithreaded hardware vertex processing");
        Test9(start, true, D3DCREATE_HARDWARE_VERTEXPROCESSING | D3DCREATE_MULTITHREADED);
        std::puts("D3D11 default device");
        Test11(factory.Get(), warp.Get(), start, 0);
        std::puts("D3D11 single-threaded device");
        Test11(factory.Get(), warp.Get(), start, D3D11_CREATE_DEVICE_SINGLETHREADED);
        Test12(factory.Get(), warp.Get(), start);
        return 0;
    }
    catch (const std::exception& ex) {
        std::fprintf(stderr, "FAIL %s\n", ex.what());
        return 1;
    }
}
